using File = System.IO.File;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using IKsCraftSyncLauncher.Models;
using IKsCraftSyncLauncher.Services;

namespace IKsCraftSyncLauncher
{
    public class ActiveDownload : System.ComponentModel.INotifyPropertyChanged
    {
        public string TransferId { get; set; } = "";
        public string SessionId { get; set; } = "";
        public string ClientId { get; set; } = "";
        public DateTime FirstSeenUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
        public DateTime? CompletedUtc { get; set; }
        public bool IsFinished { get; set; }
        private string _clientIp = "";
        private string _clientName = "";
        private string _packName = "";
        private string _fileName = "";
        private string _progressText = "";
        private string _speedText = "";
        private string _statusText = "転送中";
        private double _percentage = 0;

        public string ClientIp { get => _clientIp; set { _clientIp = value; OnPropChanged(); } }
        public string ClientName { get => _clientName; set { _clientName = value; OnPropChanged(); OnPropChanged(nameof(ClientDisplay)); } }
        public string ClientDisplay => string.IsNullOrWhiteSpace(ClientName) ? "Unknown" : ClientName;
        public string PackName { get => _packName; set { _packName = value; OnPropChanged(); } }
        public string FileName { get => _fileName; set { _fileName = value; OnPropChanged(); } }
        public string ProgressText { get => _progressText; set { _progressText = value; OnPropChanged(); } }
        public string SpeedText { get => _speedText; set { _speedText = value; OnPropChanged(); } }
        public string StatusText { get => _statusText; set { _statusText = value; OnPropChanged(); } }
        public double SpeedBytesPerSec { get; set; } // 集計用の速度数値(Bytes/sec)
        public double Percentage { get => _percentage; set { _percentage = value; OnPropChanged(); OnPropChanged(nameof(PercentageText)); } }
        public string PercentageText => $"{Math.Floor(Percentage)}%";

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        private void OnPropChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }

    public class ClientPackDownload : System.ComponentModel.INotifyPropertyChanged
    {
        private string _clientDisplay = "";
        private string _packName = "";
        private string _currentFileName = "";
        private string _filesProgressText = "";
        private string _bytesProgressText = "";
        private string _speedText = "";
        private string _statusText = "";
        private double _percentage;

        public string SessionId { get; set; } = "";
        public string ClientId { get; set; } = "";
        public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
        public bool IsTerminal { get; set; }
        public string ClientDisplay { get => _clientDisplay; set { _clientDisplay = value; OnPropChanged(); } }
        public string PackName { get => _packName; set { _packName = value; OnPropChanged(); } }
        public string CurrentFileName { get => _currentFileName; set { _currentFileName = value; OnPropChanged(); } }
        public string FilesProgressText { get => _filesProgressText; set { _filesProgressText = value; OnPropChanged(); } }
        public string BytesProgressText { get => _bytesProgressText; set { _bytesProgressText = value; OnPropChanged(); } }
        public string SpeedText { get => _speedText; set { _speedText = value; OnPropChanged(); } }
        public string StatusText { get => _statusText; set { _statusText = value; OnPropChanged(); } }
        public double Percentage { get => _percentage; set { _percentage = value; OnPropChanged(); OnPropChanged(nameof(PercentageText)); } }
        private bool _isIndeterminate;
        public bool IsIndeterminate { get => _isIndeterminate; set { _isIndeterminate = value; OnPropChanged(nameof(PercentageText)); } }
        public string PercentageText => IsIndeterminate ? "—" : $"{Math.Floor(Percentage)}%";

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        private void OnPropChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        }
    }

    public class PackVerificationResult
    {
        public List<string> Missing { get; } = new();
        public List<string> Modified { get; } = new();
        public List<string> Extra { get; } = new();
        public bool IsHealthy => Missing.Count == 0 && Modified.Count == 0 && Extra.Count == 0;
    }

    public partial class MainWindow : Window
    {
        private HostServer? _server;
        private readonly SettingsService _settingsService;
        private AppSettings _settings;
        private DispatcherTimer _pingTimer;
        private FileSystemWatcher? _crashWatcher;
        private System.Windows.Forms.NotifyIcon? _notifyIcon;
        private static Mutex? _instanceMutex;
        private static EventWaitHandle? _instanceEvent;

        private CancellationTokenSource? _syncCts;
        private SyncPauseController? _syncPauseController;
        private SyncClient? _activeSyncClient;
        private readonly HttpClient _statusHttpClient = new() { Timeout = TimeSpan.FromSeconds(2) };
        private bool _isCheckingHostStatus;
        private bool _isShuttingDown;
        private int _loaderVersionRequestId;
        private CancellationTokenSource? _loaderVersionCts;
        private string _lastMcServerStatus = "";
        private DateTime _lastClientStatusReport = DateTime.MinValue;
        private const int MaxCompletedDownloadRows = 200;
        private DispatcherTimer? _autoSyncTimer;
        private bool _autoSyncRunning;
        private DateTime _lastAutoSyncUtc = DateTime.MinValue;
        public ObservableCollection<ActiveDownload> ActiveDownloads { get; } = new ObservableCollection<ActiveDownload>();
        public ObservableCollection<ClientPackDownload> ClientPackDownloads { get; } = new ObservableCollection<ClientPackDownload>();

        public MainWindow()
        {
            bool createdNew;
            _instanceMutex = new System.Threading.Mutex(true, "IKsCraftSyncLauncher_Mutex", out createdNew);

            if (!createdNew)
            {
                try
                {
                    using (var existingEvent = System.Threading.EventWaitHandle.OpenExisting("IKsCraftSyncLauncher_Event"))
                    {
                        existingEvent.Set();
                    }
                }
                catch { }
                Environment.Exit(0);
                return;
            }

            _instanceEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "IKsCraftSyncLauncher_Event");
            System.Threading.ThreadPool.RegisterWaitForSingleObject(_instanceEvent, (state, timedOut) =>
            {
                Dispatcher.Invoke(() =>
                {
                    this.Show();
                    this.WindowState = WindowState.Normal;
                    this.Activate();
                });
            }, null, System.Threading.Timeout.Infinite, false);

            InitializeComponent();
            _settingsService = new SettingsService();
            _settings = _settingsService.LoadSettings();

            ClientHistory.ConfigureClient(new ModHistoryStore(_settingsService.DataDirectory), () => HostUrlTextBox.Text);
            Title = $"CraftSync Launcher v{AppUpdater.CurrentAppVersion}";
            HostUrlTextBox.TextChanged += (_, _) => UpdateStatusDashboardHint();
            HostUrlTextBox.Text = _settings.LastHostUrl;
            ConnectionModeComboBox.SelectedIndex =
                HostConnectionService.NormalizeMode(_settings.ConnectionMode, _settings.LastHostUrl) == HostConnectionService.HamachiMode
                    ? 1
                    : 0;
            UpdateConnectionModeHint();
            InitializeShareCodeMode();

            AppUpdateVersionTextBox.Text = _settings.AppUpdateVersion;
            AppUpdateFileTextBox.Text = _settings.AppUpdateFilePath;
            AppUpdateSha256TextBox.Text = _settings.AppUpdateSha256;
            ClientFolderTextBox.Text = _settings.ClientInstancesFolder;
            MaxKbpsTextBox.Text = _settings.MaxDownloadSpeedKbps.ToString();
            StatusDashboardUrlTextBox.Text = _settings.StatusDashboardUrl;

            ClientMemorySlider.Value = Math.Clamp(_settings.ClientAllocatedMemoryGb, (int)ClientMemorySlider.Minimum, (int)ClientMemorySlider.Maximum);
            OverrideMemoryCheckBox.IsChecked = _settings.OverrideHostMemory;
            ClientMemorySlider.IsEnabled = _settings.OverrideHostMemory;
            AutoLaunchAfterSyncCheckBox.IsChecked = _settings.AutoLaunchAfterSync;
            ForceStrictHashCheckCheckBox.IsChecked = _settings.ForceStrictHashCheck;
            ActiveDownloadsListView.ItemsSource = ActiveDownloads;
            ClientPackDownloadsListView.ItemsSource = ClientPackDownloads;
            HostMonitorExpander.IsExpanded = _settings.HostMonitorExpanded;
            HostMonitorTabControl.SelectedIndex = Math.Clamp(_settings.HostMonitorSelectedTab, 0, 2);
            UpdateHostMonitorSummary();

            // 告知板・自動同期UIの初期値
            AnnouncementTextBox.Text = _settings.HostAnnouncement;
            AutoSyncEnabledCheckBox.IsChecked = _settings.AutoSyncEnabled;
            AutoSyncMinutesTextBox.Text = _settings.AutoSyncIntervalMinutes.ToString();

            _settings.FavoritePacks ??= new List<string>();
            _settings.RecentPacks ??= new List<string>();
            _settings.BasicModInstallations ??= new List<BasicModEntry>();
            ModSidePolicy.ApplyDefaults(_settings);
            KeyState.Text=ApiKeyState();
            PackBuilderView.Configure(_settings, _settingsService, RefreshSharedPacksList,
                message => ShowTrayNotification("パック構成の変更", message));
            RefreshBasicModList();
            AutoImportBasicModsCheckBox.IsChecked = _settings.AutoImportBasicModsOnPackUpdate;
            if (string.IsNullOrWhiteSpace(_settings.ClientId)) _settings.ClientId = Guid.NewGuid().ToString("N");
            _settings.ClientDisplayName = Environment.MachineName;
            _statusHttpClient.DefaultRequestHeaders.TryAddWithoutValidation(
                "X-CraftSync-Client-Id",
                _settings.ClientId);
            _statusHttpClient.DefaultRequestHeaders.TryAddWithoutValidation(
                "X-CraftSync-Client-Name",
                _settings.ClientDisplayName);
            _settingsService.SaveSettings(_settings);
            if (_settingsService.LastError != null)
            {
                ResultTextBox.Text += $"設定を実行フォルダへ保存できなかったため、次の場所を使用します。\n{_settingsService.SettingsPath}\n";
            }

            RefreshSharedPacksList();
            RefreshLocalPacks();
            _ = UpdateLoaderVersionsAsync();

            _watch=new ServerWatch(_settingsService.DataDirectory);
            _pingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _pingTimer.Tick += async (s, e) =>
            {
                if (_isCheckingHostStatus) return;
                _isCheckingHostStatus = true;
                try
                {
                    await CheckHostStatusAsync();
                    RemoveStaleDownloadRows();
                    OpsTick();
                }
                finally
                {
                    _isCheckingHostStatus = false;
                }
            };
            _pingTimer.Start();

            // 定期自動同期: 60秒ごとに経過を確認し、設定間隔が経過した時にだけ実行する。
            _autoSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            _autoSyncTimer.Tick += async (s, e) => await AutoSyncTickAsync();
            _autoSyncTimer.Start();

            System.Drawing.Icon? trayIcon = null;
            try { trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule?.FileName ?? ""); } catch { }

            _notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = trayIcon ?? System.Drawing.SystemIcons.Application,
                Visible = true,
                Text = "CraftSync Launcher"
            };
            _notifyIcon.DoubleClick += (s, e) => { this.Show(); this.WindowState = WindowState.Normal; this.Activate(); };

            var contextMenu = new System.Windows.Forms.ContextMenuStrip();
            contextMenu.Items.Add("画面を開く", null, (s, e) => { this.Show(); this.WindowState = WindowState.Normal; this.Activate(); });
            contextMenu.Items.Add("完全終了", null, async (s, e) => await ShutdownAsync());
            _notifyIcon.ContextMenuStrip = contextMenu;

            if (!string.IsNullOrEmpty(_settings.PendingVersion) && _settings.PendingVersion == AppUpdater.CurrentAppVersion)
            {
                string changelog = _settings.PendingChangelog;
                _settings.PendingVersion = "";
                _settings.PendingChangelog = "";
                _settingsService.SaveSettings(_settings);

                Dispatcher.InvokeAsync(() =>
                {
                    ShowCopyableWindow(
                        $"🎉 アップデート完了 (v{AppUpdater.CurrentAppVersion})",
                        $"ランチャーが最新バージョンに正常に更新されました！\n\n【今回の更新内容】\n{changelog}",
                        false);
                });
            }

            AppUpdateChangelogTextBox.Text = _settings.AppUpdateChangelog;
            SetComboBoxValue(ParallelComboBox, _settings.MaxParallelDownloads.ToString());
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isShuttingDown) return;
            e.Cancel = true;
            this.Hide();
            ShowTrayNotification("CraftSync Launcher", "タスクトレイに常駐しています。\n完全に終了するには右クリックから「完全終了」を選んでください。");
        }

        private async Task ShutdownAsync()
        {
            if (PackBuilderView.Publishing)
            {
                System.Windows.MessageBox.Show("パック公開の反映が終わってから終了してください。");
                return;
            }
            if (_isShuttingDown) return;
            _isShuttingDown = true;
            _opsCts?.Cancel();
            PackBuilderView.Shutdown();

            try
            {
                _pingTimer.Stop();
                if (_autoSyncTimer != null) { _autoSyncTimer.Stop(); _autoSyncTimer = null; }
                _settingsService.FlushPendingSave();
                _loaderVersionCts?.Cancel();

                CancellationTokenSource? activeOperation = _syncCts;
                activeOperation?.Cancel();
                if (activeOperation != null)
                {
                    DateTime waitUntil = DateTime.UtcNow.AddMinutes(1);
                    while (ReferenceEquals(_syncCts, activeOperation) && DateTime.UtcNow < waitUntil)
                        await Task.Delay(100);

                    if (ReferenceEquals(_syncCts, activeOperation))
                    {
                        System.Windows.MessageBox.Show(
                            "同期処理を安全に終了できていないため、アプリを終了しませんでした。少し待ってから再度お試しください。",
                            "終了待機中",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        _pingTimer.Start();
                        _isShuttingDown = false;
                        return;
                    }
                }

                _crashWatcher?.Dispose();
                _crashWatcher = null;

                if (_server != null)
                {
                    _server.ClientReportReceived -= Server_ClientReportReceived;
                    _server.RequestLogged -= Server_RequestLogged;
                    _server.DownloadProgressUpdated -= Server_DownloadProgressUpdated;
                    _server.ClientSyncProgressUpdated -= Server_ClientSyncProgressUpdated;
                    await _server.DisposeAsync();
                    _server = null;
                }

                if (_notifyIcon != null)
                {
                    _notifyIcon.Visible = false;
                    _notifyIcon.ContextMenuStrip?.Dispose();
                    _notifyIcon.Dispose();
                    _notifyIcon = null;
                }

                _statusHttpClient.Dispose();
                _instanceEvent?.Dispose();
                _instanceEvent = null;
                try { _instanceMutex?.ReleaseMutex(); } catch (ApplicationException) { }
                _instanceMutex?.Dispose();
                _instanceMutex = null;

                System.Windows.Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                _isShuttingDown = false;
                _pingTimer.Start();
                ShowDetailedErrorWindow("終了処理エラー", "ランチャーの終了処理に失敗しました。", ex, sendToHost: false);
            }
        }

        private void ShowTrayNotification(string title, string message, System.Windows.Forms.ToolTipIcon icon = System.Windows.Forms.ToolTipIcon.Info)
        {
            _notifyIcon?.ShowBalloonTip(3000, title, message, icon);
        }

        private void SaveCurrentHostUrl()
        {
            string url = HostConnectionService.NormalizeUrl(HostUrlTextBox.Text);
            HostUrlTextBox.Text = url;
            _settings.LastHostUrl = url;
            _settings.ConnectionMode = GetSelectedConnectionMode();
            RecordRecentHostUrl(url);
            UpdateStatusDashboardHint();
            _settingsService.SaveSettings(_settings);
        }

        /// <summary>接続実績URLを最大10件保持し、障害時にフォールバック候補として使う。</summary>
        private void RecordRecentHostUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            _settings.RecentHostUrls ??= new List<string>();
            var existing = _settings.RecentHostUrls.FirstOrDefault(
                u => string.Equals(u, url, StringComparison.OrdinalIgnoreCase));
            if (existing != null) _settings.RecentHostUrls.Remove(existing);
            _settings.RecentHostUrls.Insert(0, url);
            if (_settings.RecentHostUrls.Count > 10)
                _settings.RecentHostUrls.RemoveRange(10, _settings.RecentHostUrls.Count - 10);
        }

        private SyncClient CreateSyncClient(SyncPauseController? pauseController = null)
        {
            return new SyncClient(
                _settings.MaxDownloadSpeedKbps,
                _settings.MaxParallelDownloads,
                _settings.ClientId,
                _settings.ClientDisplayName,
                pauseController: pauseController) { ReuseInstalled=true };
        }

        private string GetSelectedConnectionMode()
        {
            return (ConnectionModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString()
                ?? HostConnectionService.NormalizeMode(_settings.ConnectionMode, HostUrlTextBox.Text);
        }

        private void ConnectionModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_settings == null || ConnectionModeComboBox.SelectedItem is not ComboBoxItem item)
                return;
            _settings.ConnectionMode = HostConnectionService.NormalizeMode(item.Tag?.ToString());
            UpdateConnectionModeHint();
            UpdateStatusDashboardHint();
            _settingsService.SaveSettings(_settings);
        }

        private void UpdateConnectionModeHint()
        {
            if (ConnectionModeHintText == null) return;
            string mode = GetSelectedConnectionMode();
            ConnectionModeHintText.Text = HostConnectionService.GetHint(mode);
            ConnectionModeHintText.Foreground = mode == HostConnectionService.HamachiMode
                ? System.Windows.Media.Brushes.LightGreen
                : System.Windows.Media.Brushes.LightSkyBlue;
        }

        /// <summary>サーバー状況ダッシュボードのURL保存(空 = 接続先URLから作る)。入力しながら表示も更新する。</summary>
        private void StatusDashboardUrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_settings == null) return;
            _settings.StatusDashboardUrl = StatusDashboardUrlTextBox.Text.Trim();
            _settingsService.SaveSettingsDebounced(_settings);
            UpdateStatusDashboardHint();
        }

        /// <summary>次に開くURLをその場に表示する。失敗理由も同じ場所に出す(開く前に分かるようにする)。</summary>
        private void UpdateStatusDashboardHint()
        {
            if (StatusDashboardHintText == null || _settings == null) return;
            StatusDashboardTarget target = StatusDashboardService.Resolve(_settings.StatusDashboardUrl, HostUrlTextBox.Text);
            StatusDashboardHintText.Text = target.Error ?? target.Note;
            StatusDashboardHintText.Foreground = target.Error != null
                ? System.Windows.Media.Brushes.Orange
                : System.Windows.Media.Brushes.LightGray;
        }

        /// <summary>サーバー状況ダッシュボードを標準ブラウザで開く(クライアント・ホストの両タブから押せる)。</summary>
        private void OpenStatusDashboard_Click(object sender, RoutedEventArgs e)
        {
            StatusDashboardTarget target = StatusDashboardService.Resolve(_settings.StatusDashboardUrl, HostUrlTextBox.Text);
            UpdateStatusDashboardHint();
            if (!target.CanOpen)
            {
                System.Windows.MessageBox.Show(
                    target.Error ?? "サーバー状況のURLを決められません。",
                    "サーバー状況",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (StatusDashboardService.TryOpenInBrowser(target.Url, out string? error))
            {
                ResultTextBox.Text += $"[サーバー状況] {target.Url} を標準ブラウザで開きました。\n";
            }
            else
            {
                ResultTextBox.Text += $"[サーバー状況] {error}\n";
                System.Windows.MessageBox.Show(error, "ブラウザ起動エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RefreshLocalPacks()
        {
            PacksComboBox.Items.Clear();
            var localPacks = ReadLocalPackEntries();
            foreach (var pack in localPacks
                .OrderBy(entry => OrderPackNames(new[] { entry.PackName }).First(), StringComparer.OrdinalIgnoreCase))
            {
                PacksComboBox.Items.Add(pack.DisplayName + " (ローカル)");
            }
            if (PacksComboBox.Items.Count > 0) PacksComboBox.SelectedIndex = 0;
        }

        private List<(string PackName, string DisplayName, string FolderPath)> ReadLocalPackEntries()
        {
            var result = new List<(string PackName, string DisplayName, string FolderPath)>();
            if (!Directory.Exists(_settings.ClientInstancesFolder)) return result;

            foreach (string directory in Directory.GetDirectories(_settings.ClientInstancesFolder))
            {
                string manifestPath = Path.Combine(directory, "manifest_local.json");
                if (!File.Exists(manifestPath)) continue;
                string fallbackName = Path.GetFileName(directory);
                try
                {
                    var manifest = JsonSerializer.Deserialize<ModpackManifest>(File.ReadAllText(manifestPath));
                    string packName = string.IsNullOrWhiteSpace(manifest?.PackName)
                        ? fallbackName
                        : manifest.PackName;
                    result.Add((packName, packName, directory));
                }
                catch
                {
                    result.Add((fallbackName, fallbackName, directory));
                }
            }
            return result;
        }

        private IEnumerable<string> OrderPackNames(IEnumerable<string> names)
        {
            var favoriteSet = _settings.FavoritePacks.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var recentIndex = _settings.RecentPacks
                .Select((name, index) => new { name, index })
                .GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Min(x => x.index), StringComparer.OrdinalIgnoreCase);
            return names.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(name => favoriteSet.Contains(name))
                .ThenBy(name => recentIndex.TryGetValue(name, out int index) ? index : int.MaxValue)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase);
        }

        private static string CleanPackName(string displayName)
        {
            string[] suffixes = { " (導入済/非公開)", " (導入済)", " (未導入)", " (ローカル)" };
            foreach (string suffix in suffixes)
            {
                if (displayName.EndsWith(suffix, StringComparison.Ordinal))
                {
                    displayName = displayName[..^suffix.Length];
                    break;
                }
            }
            return displayName;
        }

        private static string MakeSafeFileNameComponent(string value, string fallback)
        {
            var invalidChars = Path.GetInvalidFileNameChars().ToHashSet();
            string safe = new(value.Select(character => invalidChars.Contains(character) ? '_' : character).ToArray());
            safe = safe.Trim().TrimEnd('.');
            if (safe.Length > 80) safe = safe[..80];
            return string.IsNullOrWhiteSpace(safe) || safe is "." or ".." ? fallback : safe;
        }

        private string? GetSelectedPackName() => PacksComboBox.SelectedItem == null ? null : CleanPackName(PacksComboBox.SelectedItem.ToString() ?? string.Empty);

        private string GetClientPackFolder(string packName, ModpackManifest? manifest = null)
        {
            return PackPathService.GetPackFolder(_settings.ClientInstancesFolder, packName);
        }

        private void MarkPackRecent(string packName)
        {
            _settings.RecentPacks.RemoveAll(name => name.Equals(packName, StringComparison.OrdinalIgnoreCase));
            _settings.RecentPacks.Insert(0, packName);
            while (_settings.RecentPacks.Count > 10) _settings.RecentPacks.RemoveAt(_settings.RecentPacks.Count - 1);
            _settingsService.SaveSettings(_settings);
        }

        private void RefreshSharedPacksList() { SharedPacksListBox.ItemsSource = null; SharedPacksListBox.ItemsSource = _settings.SharedPacks; }
        private async void OnHostConfigChanged(object sender, SelectionChangedEventArgs e) { await UpdateLoaderVersionsAsync(); }

        private async Task UpdateLoaderVersionsAsync()
        {
            if (McVersionComboBox == null || LoaderTypeComboBox == null || LoaderVersionComboBox == null) return;
            string? mc = (McVersionComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            string? loader = (LoaderTypeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            if (string.IsNullOrEmpty(mc) || string.IsNullOrEmpty(loader)) return;

            int requestId = Interlocked.Increment(ref _loaderVersionRequestId);
            var requestCts = new CancellationTokenSource();
            CancellationTokenSource? previousRequest = Interlocked.Exchange(ref _loaderVersionCts, requestCts);
            previousRequest?.Cancel();

            LoaderVersionComboBox.IsEnabled = false; LoaderVersionComboBox.Text = "取得中...";
            try
            {
                var versions = await new LoaderVersionService().GetLoaderVersionsAsync(mc, loader, requestCts.Token);
                if (requestId != Volatile.Read(ref _loaderVersionRequestId)) return;
                LoaderVersionComboBox.Items.Clear();
                foreach (var ver in versions) LoaderVersionComboBox.Items.Add(ver);

                if (SharedPacksListBox.SelectedItem is SharedPack selected)
                {
                    LoaderVersionComboBox.Text = selected.LoaderVersion;
                    LoaderVersionComboBox.IsEnabled = false;
                }
                else
                {
                    if (LoaderVersionComboBox.Items.Count > 0)
                        LoaderVersionComboBox.SelectedIndex = 0;
                    else
                        LoaderVersionComboBox.Text = string.Empty;
                    LoaderVersionComboBox.IsEnabled = true;
                }
            }
            catch (OperationCanceledException) when (requestCts.IsCancellationRequested)
            {
                // 新しい選択に切り替わったため、古い応答は反映しない。
            }
            finally
            {
                Interlocked.CompareExchange(ref _loaderVersionCts, null, requestCts);
                requestCts.Dispose();
            }
        }

        private void SetComboBoxValue(System.Windows.Controls.ComboBox cb, string val) { foreach (ComboBoxItem item in cb.Items) if (string.Equals(item.Content?.ToString(), val, StringComparison.OrdinalIgnoreCase)) { cb.SelectedItem = item; break; } }

        private string GetActualVersionId(string loader, string mcVersion)
        {
            return LoaderInfoService.GetLauncherVersionId(loader, mcVersion);
        }

        private static int GetRequiredJavaMajorVersion(string minecraftVersion)
        {
            return Version.TryParse(minecraftVersion, out Version? parsed) && parsed >= new Version(1, 20, 5)
                ? 21
                : 17;
        }

        private static (string Type, string Version) ParseLoader(string loader)
        {
            return LoaderInfoService.Parse(loader);
        }

        private int GetFinalMemoryGb(int hostMemoryGb)
        {
            if (_settings.OverrideHostMemory)
            {
                _settings.ClientAllocatedMemoryGb = (int)ClientMemorySlider.Value;
                _settingsService.SaveSettings(_settings);
                return _settings.ClientAllocatedMemoryGb;
            }
            return hostMemoryGb;
        }

        // ==========================================
        //  ホスト (配信・管理) 用処理
        // ==========================================
        private void ManageModHistory_Click(object sender, RoutedEventArgs e)
        {
            var view = new ModHistoryView();
            var dialog = new Window
            {
                Owner = this, Title = "MODプレイ記録の管理  ·  ホスト", Content = view,
                Width = 1120, Height = 810, MinWidth = 680, MinHeight = 490,
                Background = Background, Resources = Resources,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            view.ConfigureHost(new ModHistoryStore(_settingsService.DataDirectory), _settings.SharedPacks);
            dialog.Closing += (_, args) => args.Cancel = view.CancelIfBusy();
            dialog.ShowDialog();
        }

        private void CopyHostId_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string id = ManifestTrust.Local.HostId();
                System.Windows.Clipboard.SetText(id);
                System.Windows.MessageBox.Show(this, $"署名IDをコピーしました。\n{id}\n\n本人確認のできる別の連絡手段で参加者に伝えてください。", "ホストの署名ID");
            }
            catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "署名IDの取得に失敗しました"); }
        }

        private void RegisterHostId_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string url = HostConnectionService.NormalizeUrl(HostUrlTextBox.Text);
                var trust = ManifestTrust.Local;
                string? old = trust.RegisteredId(url);
                string id = Microsoft.VisualBasic.Interaction.InputBox(
                    $"接続先　{url}\n登録済み　{old ?? "なし"}\n\nホスト本人から別経路で受け取った64桁の署名IDを貼り付けてください。",
                    "署名IDを登録").Trim().ToUpperInvariant();
                if (id.Length == 0) return;
                if (!ManifestTrust.IsId(id)) throw new ManifestTrustException("署名IDは64桁の16進数で入力してください。");
                string warning = old != null && old != id ? $"以前の署名IDと異なります。変更理由をホスト本人に確認してください。\n旧　{old}\n\n" : "";
                if (System.Windows.MessageBox.Show(this, $"{warning}このホストのMODはPC上でコードを実行できます。信頼して登録しますか？\n\n{url}\n{id}",
                    "署名IDの確認", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                trust.Register(url, id);
                HostUrlTextBox.Text = url;
                ResultTextBox.Text += $"[接続] {url} の署名IDを登録しました。\n";
            }
            catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "署名IDの登録に失敗しました"); }
        }

        private async void StartServerButton_Click(object sender, RoutedEventArgs e)
        {
            SetBusy("配信前チェック中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                var preflight = await BuildHostPreflightReportAsync();
                BusyOverlay.Visibility = Visibility.Collapsed;
                if (preflight.HasErrors)
                {
                    ShowCopyableWindow("配信前チェック", preflight.Report, true);
                    return;
                }

                var changedPacks = preflight.ChangedPacks;

                if (changedPacks.Count > 0)
                {
                    if (!ShowHostUnsyncedPacksDialog(changedPacks)) return;
                    SetBusy("変更を適用（ハッシュ再計算）しています...");
                    BusyOverlay.Visibility = Visibility.Visible;
                    foreach (var p in changedPacks)
                    {
                        int previousVersion = p.PackVersion;
                        p.PackVersion = checked(p.PackVersion + 1);
                        try
                        {
                            await SaveHostManifestAsync(p, false);
                        }
                        catch
                        {
                            p.PackVersion = previousVersion;
                            throw;
                        }
                        _settingsService.SaveSettings(_settings);
                        AddHistoryEntry(
                            "ホスト更新",
                            p.Name,
                            $"自動検知した変更を反映し、パックを v{p.PackVersion} に更新しました",
                            $"フォルダ: {p.FolderPath}");
                    }
                    RefreshSharedPacksList();
                    BusyOverlay.Visibility = Visibility.Collapsed;
                }

                var server = new HostServer(settingsService: _settingsService);
                server.ClientReportReceived += Server_ClientReportReceived;
                server.RequestLogged += Server_RequestLogged;
                server.DownloadProgressUpdated += Server_DownloadProgressUpdated;
                server.ClientSyncProgressUpdated += Server_ClientSyncProgressUpdated;
                try
                {
                    server.Start();
                    _server = server;
                }
                catch
                {
                    server.ClientReportReceived -= Server_ClientReportReceived;
                    server.RequestLogged -= Server_RequestLogged;
                    server.DownloadProgressUpdated -= Server_DownloadProgressUpdated;
                    server.ClientSyncProgressUpdated -= Server_ClientSyncProgressUpdated;
                    await server.DisposeAsync();
                    throw;
                }

                StartServerButton.IsEnabled = false; StopServerButton.IsEnabled = true;
                HostStatusText.Text = "稼働中"; HostStatusText.Foreground = System.Windows.Media.Brushes.LightGreen;
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("サーバー起動エラー", "ホスト配信サーバーを開始できませんでした。", ex, sendToHost: false);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private async void PreflightCheckButton_Click(object sender, RoutedEventArgs e)
        {
            SetBusy("配信前チェック中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                var result = await BuildHostPreflightReportAsync();
                ShowCopyableWindow("配信前チェック", result.Report, result.HasErrors);
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("配信前チェックエラー", "配信前チェックを完了できませんでした。", ex, sendToHost: false);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private async Task<(bool HasErrors, string Report, List<SharedPack> ChangedPacks)> BuildHostPreflightReportAsync()
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            var ok = new List<string>();
            var changedPacks = new List<SharedPack>();

            var activePacks = _settings.SharedPacks.Where(p => p.IsSharing).ToList();
            if (activePacks.Count == 0)
            {
                try
                {
                    if (new ModHistoryStore(_settingsService.DataDirectory).LoadHost().History.Count > 0)
                        ok.Add("MODプレイ記録のみを配信します。");
                    else errors.Add("共有ONのパックまたはMODプレイ記録が必要です。");
                }
                catch (Exception ex) { errors.Add($"MODプレイ記録を読み取れません。{ex.Message}"); }
            }

            var duplicateNames = activePacks
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            foreach (var name in duplicateNames) errors.Add($"同名の共有パックがあります: {name}");

            foreach (var pack in activePacks)
            {
                string label = string.IsNullOrWhiteSpace(pack.Name) ? "(名前未設定)" : pack.Name;
                if (string.IsNullOrWhiteSpace(pack.Name)) errors.Add("表示名が空の共有パックがあります。");
                else if (!PackPathService.IsValidPackName(pack.Name)) errors.Add($"{label}: Windowsのフォルダ名として使用できない文字・形式が含まれています。");
                if (string.IsNullOrWhiteSpace(pack.FolderPath))
                {
                    errors.Add($"{label}: フォルダが未指定です。");
                    continue;
                }
                if (!Directory.Exists(pack.FolderPath))
                {
                    errors.Add($"{label}: フォルダが見つかりません。");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(pack.MinecraftVersion)) errors.Add($"{label}: MCバージョンが未設定です。");
                if (string.IsNullOrWhiteSpace(pack.LoaderType)) errors.Add($"{label}: ローダー種別が未設定です。");
                else if (!LoaderInfoService.IsSupportedType(pack.LoaderType))
                    errors.Add($"{label}: ローダー種別が Fabric/Forge/NeoForge 以外です。");
                else if (pack.LoaderType.Equals("NeoForge", StringComparison.OrdinalIgnoreCase) &&
                    !LoaderInfoService.IsNeoForgeMinecraftVersionSupported(pack.MinecraftVersion))
                    errors.Add($"{label}: Minecraft {pack.MinecraftVersion} はNeoForgeの対応範囲外です。");
                if (string.IsNullOrWhiteSpace(pack.LoaderVersion)) errors.Add($"{label}: ローダーバージョンが未設定です。");
                if (pack.AllocatedMemoryGb < 2 || pack.AllocatedMemoryGb > 16) warnings.Add($"{label}: メモリ割り当てが通常範囲外です ({pack.AllocatedMemoryGb} GB)。");
                if (!Directory.Exists(Path.Combine(pack.FolderPath, "mods"))) warnings.Add($"{label}: mods フォルダがありません。");
                string manifestPath = Path.Combine(pack.FolderPath, "manifest_host.json");
                if (!File.Exists(manifestPath))
                {
                    warnings.Add($"{label}: manifest_host.json がありません。配信開始時に生成できます。");
                    changedPacks.Add(pack);
                    continue;
                }

                try
                {
                    var oldManifest = JsonSerializer.Deserialize<ModpackManifest>(await File.ReadAllTextAsync(manifestPath));
                    var currentManifest = await Task.Run(() => new ManifestBuilder { Progress = new UiProgress(this) }.BuildManifestAsync(
                        pack.FolderPath,
                        calculateHash: true,
                        initialSyncOnlyPatterns: pack.InitialSyncOnlyPatterns));
                    bool changed = ManifestFilesDiffer(oldManifest, currentManifest);
                    if (changed)
                    {
                        warnings.Add($"{label}: パック内容が manifest から変わっています。配信開始時に更新できます。");
                        changedPacks.Add(pack);
                    }
                    else ok.Add($"{label}: パック構成OK");
                }
                catch (Exception ex)
                {
                    warnings.Add($"{label}: manifest の確認に失敗しました ({ex.Message})。");
                    changedPacks.Add(pack);
                }
            }

            if (!string.IsNullOrWhiteSpace(_settings.AppUpdateVersion) && !Version.TryParse(_settings.AppUpdateVersion, out _))
                warnings.Add("ランチャー更新版のバージョン表記が数値バージョンとして読めません。");
            if (!string.IsNullOrWhiteSpace(_settings.AppUpdateFilePath) && !File.Exists(_settings.AppUpdateFilePath))
            {
                warnings.Add("ランチャー更新版EXEのパスが見つかりません。");
            }
            else if (!string.IsNullOrWhiteSpace(_settings.AppUpdateFilePath))
            {
                try
                {
                    string actualHash = await AppUpdater.CalculateSha256Async(_settings.AppUpdateFilePath);
                    if(!ReleaseCheck.Verify(_settings.AppUpdateVersion,actualHash,ReleaseCheck.Read(_settings.AppUpdateFilePath)))
                        warnings.Add("更新署名が無効です。EXE と同名の .exe.sig と版を確認してください。v4.4.0 以降は適用できません。");
                    else ok.Add("更新EXEの署名を確認しました。");
                    bool hashChanged = !actualHash.Equals(_settings.AppUpdateSha256, StringComparison.OrdinalIgnoreCase);
                    _settings.AppUpdateSha256 = actualHash;
                    AppUpdateSha256TextBox.Text = actualHash;
                    _settingsService.SaveSettings(_settings);
                    ok.Add(hashChanged ? "ランチャー更新版EXEのSHA256を自動計算・保存しました" : "ランチャー更新版EXEのSHA256一致");
                }
                catch (Exception ex)
                {
                    warnings.Add($"ランチャー更新版EXEのSHA256確認に失敗しました ({ex.Message})。");
                }
            }
            var sb = new StringBuilder();
            sb.AppendLine("【配信前チェック結果】");
            sb.AppendLine($"実行日時: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine();
            AppendReportSection(sb, "エラー", errors);
            AppendReportSection(sb, "注意", warnings);
            AppendReportSection(sb, "OK", ok);
            if (errors.Count == 0 && warnings.Count == 0) sb.AppendLine("問題は見つかりませんでした。");
            if (errors.Count > 0) sb.AppendLine("\nエラーを直すまで配信開始は止めます。注意だけなら配信開始時に自動更新できるものがあります。");

            return (errors.Count > 0, sb.ToString(), changedPacks);
        }

        private static void AppendReportSection(StringBuilder sb, string title, List<string> items)
        {
            if (items.Count == 0) return;
            sb.AppendLine($"【{title}】");
            foreach (var item in items) sb.AppendLine($"・{item}");
            sb.AppendLine();
        }

        private static bool ManifestFilesDiffer(ModpackManifest? previous, ModpackManifest current)
        {
            if (previous == null) return true;
            var previousFiles = previous.Files.ToDictionary(f => f.Path.Replace("\\", "/"), StringComparer.OrdinalIgnoreCase);
            var currentFiles = current.Files.ToDictionary(f => f.Path.Replace("\\", "/"), StringComparer.OrdinalIgnoreCase);
            if (previousFiles.Count != currentFiles.Count) return true;

            return previousFiles.Any(item =>
                !currentFiles.TryGetValue(item.Key, out var currentFile) ||
                currentFile.Size != item.Value.Size ||
                !string.Equals(currentFile.Hash, item.Value.Hash, StringComparison.OrdinalIgnoreCase));
        }

        private static async Task WriteJsonAtomicallyAsync<T>(string filePath, T value)
        {
            string tempPath = filePath + $".tmp-{Guid.NewGuid():N}";
            try
            {
                string json = JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(tempPath, json);
                File.Move(tempPath, filePath, true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private bool ShowHostUnsyncedPacksDialog(List<SharedPack> changedPacks)
        {
            bool doUpdate = false;
            var win = new Window { Title = "未更新の変更を検知", Width = 500, Height = 350, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, Background = System.Windows.Media.Brushes.WhiteSmoke };
            var grid = new Grid { Margin = new Thickness(15) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            grid.Children.Add(new TextBlock { Text = "以下のパックにファイルの変更が見つかりました。\n配信を開始する前に、更新(ハッシュ値計算)を行い、各パックのバージョンを +1 します。\nconfig は常に同期し、初回限定パターンに一致する設定だけ既存環境では上書きしません。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });

            var spPacks = new StackPanel();
            foreach (var p in changedPacks)
            {
                spPacks.Children.Add(new TextBlock
                {
                    Text = $"・{p.Name}",
                    Margin = new Thickness(0, 5, 0, 5),
                    FontWeight = FontWeights.Bold
                });
            }
            var scroll = new ScrollViewer { Content = spPacks, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 15) };
            Grid.SetRow(scroll, 1); grid.Children.Add(scroll);

            var bp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            var b1 = new System.Windows.Controls.Button { Content = "更新して配信開始", Width = 130, Height = 30, Margin = new Thickness(5), Background = System.Windows.Media.Brushes.LightGreen, FontWeight = FontWeights.Bold };
            b1.Click += (s, e) => { doUpdate = true; win.Close(); };
            var b3 = new System.Windows.Controls.Button { Content = "キャンセル", Width = 100, Height = 30, Margin = new Thickness(5) }; b3.Click += (s, e) => win.Close();
            bp.Children.Add(b1); bp.Children.Add(b3); Grid.SetRow(bp, 2); grid.Children.Add(bp);
            win.Content = grid; win.ShowDialog();
            return doUpdate;
        }

        private async void StopServerButton_Click(object sender, RoutedEventArgs e)
        {
            HostServer? server = _server;
            _server = null;
            if (server != null)
            {
                server.ClientReportReceived -= Server_ClientReportReceived;
                server.RequestLogged -= Server_RequestLogged;
                server.DownloadProgressUpdated -= Server_DownloadProgressUpdated;
                server.ClientSyncProgressUpdated -= Server_ClientSyncProgressUpdated;
                await server.DisposeAsync();
            }
            StartServerButton.IsEnabled = true; StopServerButton.IsEnabled = false;
            HostStatusText.Text = "停止中"; HostStatusText.Foreground = System.Windows.Media.Brushes.Salmon;
            ActiveDownloads.Clear();
            ClientPackDownloads.Clear();
            UpdateHostMonitorSummary();
        }

        private void Server_ClientReportReceived(object? sender, ClientReportEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                string packName = "Unknown";
                string clientName = "Unknown";
                string summary = "";
                BuildDiagnostics? diagnosis=null;
                string logContent = "ログが読み込めませんでした";
                try
                {
                    ClientReportPayload? payload = JsonSerializer.Deserialize<ClientReportPayload>(e.ReportJson);
                    if (payload != null)
                    {
                        packName = string.IsNullOrWhiteSpace(payload.PackName) ? "Unknown" : payload.PackName;
                        clientName = string.IsNullOrWhiteSpace(payload.ClientName) ? "Unknown" : payload.ClientName;
                        summary = payload.Summary;
                        logContent = payload.Log;
                        if(e.ReportType=="Crash")
                        {
                            logContent=CrashReports.Logs(payload);
                            diagnosis=new BuildDiagnostics(payload.Cause,payload.Advice,logContent);
                        }
                    }
                }
                catch
                {
                    // 1.5.3以前のクラッシュレポート形式も受信する。
                    try
                    {
                        using var doc = JsonDocument.Parse(e.ReportJson);
                        packName = doc.RootElement.GetProperty("PackName").GetString() ?? "Unknown";
                        logContent = doc.RootElement.GetProperty("Log").GetString() ?? "";
                    }
                    catch { }
                }
                bool isCrash = e.ReportType.Equals("Crash", StringComparison.OrdinalIgnoreCase);
                string saveDir = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory,
                    isCrash ? "CrashLogs" : "ClientErrorLogs");
                string safePackName = MakeSafeFileNameComponent(packName, "UnknownPack");
                string safeClientName = MakeSafeFileNameComponent(clientName, "UnknownClient");
                string reportPrefix = isCrash ? "Crash" : "ClientError";
                string fileName = $"{reportPrefix}_{safePackName}_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{safeClientName}.txt";
                string savedContent =
                    $"種類: {(isCrash ? "Minecraftクラッシュ" : "ランチャーエラー")}\n" +
                    $"クライアント: {clientName}\n" +
                    $"対象パック: {packName}\n" +
                    $"概要: {summary}\n\n" +
                    (diagnosis?.Report ?? logContent);
                string savedPath=Path.Combine(saveDir,fileName);
                try
                {
                    Directory.CreateDirectory(saveDir);
                    File.WriteAllText(savedPath,savedContent);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
                {
                    savedPath="テキストの保存に失敗しました。"+ex.Message;
                }

                string reportLabel = isCrash ? "クラッシュレポート" : "クライアントエラーログ";
                ShowTrayNotification(
                    $"⚠️ {reportLabel}受信",
                    $"{clientName} ({packName})",
                    System.Windows.Forms.ToolTipIcon.Warning);

                if(diagnosis!=null)
                {
                    var shown=diagnosis with {Log=$"送信元PC: {clientName}\n対象パック: {packName}\n概要: {summary}\n保存先: {savedPath}\n\n"+diagnosis.Log};
                    new BuildFailureWindow(shown) { Owner=this,Title=$"クラッシュ診断  {clientName}  /  {packName}" }.ShowDialog();
                    return;
                }
                ShowCopyableWindow(
                    $"⚠️ {reportLabel}受信 ({clientName})",
                    $"送信元PC: {clientName}\n対象パック: {packName}\n概要: {summary}\n保存先: {savedPath}\n\n【ログ内容】\n{logContent}",
                    true);
            }));
        }
        private void Server_RequestLogged(object? sender, LogEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                HostResultTextBox.AppendText(e.Message + "\n");
                if (HostResultTextBox.Text.Length > 200_000)
                    HostResultTextBox.Text = HostResultTextBox.Text[^150_000..];
                HostResultTextBox.ScrollToEnd();
            }));
        }

        // ★修正: 個別セッションおよびホスト全体の送信速度(帯域幅)を集計して単位付きでリアルタイム描画
        private void Server_DownloadProgressUpdated(object? sender, DownloadProgressEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                DateTime now = DateTime.UtcNow;
                var existing = ActiveDownloads.FirstOrDefault(download => download.TransferId == e.TransferId);
                double percent = e.TotalBytes > 0
                    ? Math.Clamp((double)e.BytesSent / e.TotalBytes * 100, 0, 100)
                    : e.IsFinished ? 100 : 0;
                string progressText = $"{FormatBytes(e.BytesSent)} / {FormatBytes(e.TotalBytes)}";

                // 非常に短い転送では開始と完了が同じ描画フレーム内で処理される。
                // 完了イベントしか届かなかった場合も行を作り、最低表示時間までは保持する。
                if (existing == null)
                {
                    existing = new ActiveDownload
                    {
                        TransferId = e.TransferId,
                        SessionId = e.SessionId,
                        ClientId = e.ClientId,
                        FirstSeenUtc = now,
                        LastUpdatedUtc = now,
                        ClientIp = e.ClientIp,
                        ClientName = e.ClientName,
                        PackName = e.PackName,
                        FileName = e.FileName.Replace("\\", "/"),
                        ProgressText = progressText,
                        SpeedText = e.IsFinished ? "-" : FormatSpeed(e.SpeedBytesPerSec),
                        SpeedBytesPerSec = e.IsFinished ? 0 : e.SpeedBytesPerSec,
                        Percentage = percent,
                        IsFinished = e.IsFinished,
                        CompletedUtc = e.IsFinished ? now : null,
                        StatusText = e.IsFinished
                            ? (!e.Interrupted && e.BytesSent == e.TotalBytes ? "完了" : "中断")
                            : "転送中"
                    };
                    ActiveDownloads.Add(existing);
                }
                else
                {
                    existing.LastUpdatedUtc = now;
                    if (!string.IsNullOrWhiteSpace(e.SessionId)) existing.SessionId = e.SessionId;
                    if (!string.IsNullOrWhiteSpace(e.ClientId)) existing.ClientId = e.ClientId;
                    existing.ClientIp = e.ClientIp;
                    existing.ClientName = e.ClientName;
                    existing.PackName = e.PackName;
                    existing.FileName = e.FileName.Replace("\\", "/");
                    existing.ProgressText = progressText;
                    existing.Percentage = percent;

                    if (e.IsFinished)
                    {
                        existing.IsFinished = true;
                        existing.CompletedUtc ??= now;
                        existing.StatusText = !e.Interrupted && e.BytesSent == e.TotalBytes ? "完了" : "中断";
                        existing.SpeedBytesPerSec = 0;
                        existing.SpeedText = "-";
                    }
                    else
                    {
                        existing.IsFinished = false;
                        existing.CompletedUtc = null;
                        existing.StatusText = "転送中";
                        existing.SpeedBytesPerSec = e.SpeedBytesPerSec;
                        existing.SpeedText = FormatSpeed(e.SpeedBytesPerSec);
                    }
                }

                TrimCompletedDownloadRows();
                UpdateHostMonitorSummary();
            }));
        }

        private void Server_ClientSyncProgressUpdated(
            object? sender,
            ClientSyncProgressEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ClientSyncProgressReport report = e.Report;
                var existing = ClientPackDownloads.FirstOrDefault(
                    download => download.SessionId == report.SessionId);
                if (existing?.IsTerminal == true) return;
                string clientDisplay = string.IsNullOrWhiteSpace(report.ClientName)
                    ? "Unknown"
                    : report.ClientName;
                string currentFile = string.IsNullOrWhiteSpace(report.CurrentFileName)
                    ? "-"
                    : report.CurrentFileName.Replace("\\", "/");
                string filesProgress = report.TotalFiles > 0
                    ? $"{Math.Min(report.CompletedFiles, report.TotalFiles)}/{report.TotalFiles}"
                    : "-";
                string bytesProgress = report.TotalBytes > 0
                    ? $"{FormatBytes(Math.Min(report.BytesDownloaded, report.TotalBytes))} / {FormatBytes(report.TotalBytes)}"
                    : report.BytesDownloaded > 0 ? $"{FormatBytes(report.BytesDownloaded)} 受信" : "-";
                bool terminal = report.Status is "完了" or "失敗" or "キャンセル";

                if (existing == null)
                {
                    existing = new ClientPackDownload
                    {
                        SessionId = report.SessionId,
                        ClientId = report.ClientId
                    };
                    ClientPackDownloads.Add(existing);
                }

                existing.LastUpdatedUtc = DateTime.UtcNow;
                existing.IsTerminal = terminal;
                existing.ClientId = report.ClientId;
                existing.ClientDisplay = clientDisplay;
                existing.PackName = report.PackName;
                existing.CurrentFileName = currentFile;
                existing.FilesProgressText = filesProgress;
                existing.BytesProgressText = bytesProgress;
                existing.SpeedText = report.SpeedBytesPerSec > 0 ? FormatSpeed(report.SpeedBytesPerSec) : "-";
                existing.IsIndeterminate = report.IsIndeterminate;
                existing.StatusText = report.Status;
                existing.Percentage = report.Percentage;
                UpdateHostMonitorSummary();
            }));
        }

        private async void SelectAppUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "実行ファイル (*.exe)|*.exe" };
            if (dialog.ShowDialog() != true) return;

            SetBusy("更新EXEのSHA256を計算中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                string hash = await AppUpdater.CalculateSha256Async(dialog.FileName, progress: new UiProgress(this));
                string version=System.Diagnostics.FileVersionInfo.GetVersionInfo(dialog.FileName).ProductVersion??"";
                if(!ReleaseCheck.Verify(version,hash,ReleaseCheck.Read(dialog.FileName)))
                {
                    System.Windows.MessageBox.Show("更新ファイルの署名を確認できません。対応する .exe.sig を同じフォルダに置いてください。");
                    return;
                }
                AppUpdateVersionTextBox.Text=version;
                AppUpdateFileTextBox.Text = dialog.FileName;
                AppUpdateSha256TextBox.Text = hash;
                _settings.AppUpdateFilePath = dialog.FileName;
                _settings.AppUpdateSha256 = hash;
                _settingsService.SaveSettings(_settings);
            }
            catch (Exception ex) { ShowDetailedErrorWindow("SHA256計算エラー", "更新EXEのSHA256計算に失敗しました。", ex, sendToHost: false); }
            finally { BusyOverlay.Visibility = Visibility.Collapsed; }
        }
        private void AppUpdateSetting_Changed(object sender, TextChangedEventArgs e) { if (_settings != null) { _settings.AppUpdateVersion = AppUpdateVersionTextBox.Text; _settingsService.SaveSettingsDebounced(_settings); } }
        private void AppUpdateChangelog_Changed(object sender, TextChangedEventArgs e)
        {
            if (_settings == null) return;
            _settings.AppUpdateChangelog = AppUpdateChangelogTextBox.Text;
            _settingsService.SaveSettingsDebounced(_settings);
        }
        private void SelectPackFolder_Click(object sender, RoutedEventArgs e) { var d = new Microsoft.Win32.OpenFolderDialog(); if (d.ShowDialog() == true) { SharedPacksListBox.SelectedItem = null; ServerFolderBox.Clear(); IncludeWaystonesBox.IsChecked = false; PackFolderTextBox.Text = d.FolderName; if (string.IsNullOrEmpty(PackNameTextBox.Text)) PackNameTextBox.Text = Path.GetFileName(d.FolderName); } }
        private void OpenHostPackFolder_Click(object sender, RoutedEventArgs e) { string f = PackFolderTextBox.Text; if (Directory.Exists(f)) Process.Start(new ProcessStartInfo { FileName = f, UseShellExecute = true }); else System.Windows.MessageBox.Show("有効なフォルダが指定されていません。"); }

        private void SharedPacksListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ServerFolderBox.Text = (SharedPacksListBox.SelectedItem as SharedPack)?.ServerFolderPath ?? "";
            IncludeWaystonesBox.IsChecked = (SharedPacksListBox.SelectedItem as SharedPack)?.IncludeWaystones ?? false;
            if (SharedPacksListBox.SelectedItem is SharedPack s) { PackFolderTextBox.Text = s.FolderPath; PackNameTextBox.Text = s.Name; SetComboBoxValue(McVersionComboBox, s.MinecraftVersion); SetComboBoxValue(LoaderTypeComboBox, s.LoaderType); LoaderVersionComboBox.Text = s.LoaderVersion; MemorySlider.Value = s.AllocatedMemoryGb; ConfigPatternsTextBox.Text = string.Join(Environment.NewLine, s.InitialSyncOnlyPatterns); McVersionComboBox.IsEnabled = false; LoaderTypeComboBox.IsEnabled = false; LoaderVersionComboBox.IsEnabled = false; }
            else { McVersionComboBox.IsEnabled = true; LoaderTypeComboBox.IsEnabled = true; LoaderVersionComboBox.IsEnabled = true; }
        }
        private void OnSharingCheckboxClick(object sender, RoutedEventArgs e) { int idx = SharedPacksListBox.SelectedIndex; _settingsService.SaveSettings(_settings); RefreshSharedPacksList(); if (idx >= 0 && idx < SharedPacksListBox.Items.Count) SharedPacksListBox.SelectedIndex = idx; }

        private async Task SaveHostManifestAsync(SharedPack pack, bool isNew)
        {
            var patterns = PackSyncPolicy.NormalizeInitialSyncOnlyPatterns(pack.InitialSyncOnlyPatterns);
            var m = await Task.Run(() => new ManifestBuilder { Progress = new UiProgress(this) }
                .BuildManifestAsync(pack.FolderPath, calculateHash: true, initialSyncOnlyPatterns: patterns));
            m.PackName = pack.Name; m.PackId = pack.Id; m.MinecraftVersion = pack.MinecraftVersion; m.Loader = $"{pack.LoaderType.ToLowerInvariant()}-{pack.LoaderVersion}"; m.AllocatedMemoryGb = pack.AllocatedMemoryGb; m.PackVersion = pack.PackVersion; m.InitialSyncOnlyPatterns = patterns;
            var previous=RevisionTools.Load(pack.FolderPath);
            m.Changes=RevisionTools.Changes(previous,m);
            if(!isNew && m.Changes!="変更なし" && Directory.Exists(pack.ServerFolderPath))
                await Task.Run(()=>RevisionTools.Backup(pack.ServerFolderPath,default));
            SetBusy("配信用ファイル一覧を保存中");
            await WriteJsonAtomicallyAsync(Path.Combine(pack.FolderPath, "manifest_host.json"), m);
            if(_settings.DiscordEnabled && m.Changes!="変更なし") _=ServerWatch.NotifyAsync($"パック更新  {pack.Name} v{pack.PackVersion}");
        }

        private List<string> GetInitialSyncOnlyPatternsFromEditor()
        {
            var patterns = PackSyncPolicy.NormalizeInitialSyncOnlyPatterns(
                ConfigPatternsTextBox.Text.Split(
                    new[] { '\r', '\n', ';' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return patterns.Count > 0
                ? patterns
                : PackSyncPolicy.DefaultInitialSyncOnlyPatterns.ToList();
        }

        private async void AddPack_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(PackFolderTextBox.Text) || string.IsNullOrEmpty(PackNameTextBox.Text)) return;
            if (!PackPathService.IsValidPackName(PackNameTextBox.Text))
            {
                System.Windows.MessageBox.Show("表示名には、フォルダ区切り・予約名・末尾の空白やピリオドを使用できません。", "パック名エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!LoaderInfoService.IsSupportedType(LoaderTypeComboBox.Text))
            {
                System.Windows.MessageBox.Show("対応するローダーは Fabric、Forge、NeoForge です。", "ローダーエラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (LoaderTypeComboBox.Text.Equals("NeoForge", StringComparison.OrdinalIgnoreCase) &&
                !LoaderInfoService.IsNeoForgeMinecraftVersionSupported(McVersionComboBox.Text))
            {
                System.Windows.MessageBox.Show($"Minecraft {McVersionComboBox.Text} に対応するNeoForgeは取得できません。", "ローダーエラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(LoaderVersionComboBox.Text) || LoaderVersionComboBox.Text == "取得中...")
            {
                System.Windows.MessageBox.Show("ローダーバージョンを選択または入力してください。", "ローダーエラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var newPack = new SharedPack { IncludeWaystones = IncludeWaystonesBox.IsChecked == true, ServerFolderPath = ServerFolderBox.Text, Id = Guid.NewGuid().ToString("N"), Name = PackNameTextBox.Text, FolderPath = PackFolderTextBox.Text, MinecraftVersion = McVersionComboBox.Text, LoaderType = LoaderTypeComboBox.Text, LoaderVersion = LoaderVersionComboBox.Text, AllocatedMemoryGb = (int)MemorySlider.Value, IsSharing = true, PackVersion = 1, InitialSyncOnlyPatterns = GetInitialSyncOnlyPatternsFromEditor() };
            SetBusy("新規パックを処理中(ハッシュ計算)..."); BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                string basicModReport = string.Empty;
                bool basicModFailure = false;
                if (_settings.AutoImportBasicModsOnPackUpdate)
                {
                    SetBusy("便利・最適化MODを導入中...");
                    (basicModReport, _, basicModFailure) = await ImportBasicModsForPackUpdateAsync(
                        newPack.FolderPath, newPack.MinecraftVersion, newPack.LoaderType);
                    SetBusy("新規パックを処理中(ハッシュ計算)...");
                }

                await SaveHostManifestAsync(newPack, true);
                _settings.SharedPacks.Add(newPack); _settingsService.SaveSettings(_settings);
                AddHistoryEntry("ホスト登録", newPack.Name, $"新規パックを登録しました (v{newPack.PackVersion})", $"フォルダ: {newPack.FolderPath}\nMinecraft: {newPack.MinecraftVersion}\nLoader: {newPack.LoaderType}-{newPack.LoaderVersion}" + (string.IsNullOrWhiteSpace(basicModReport) ? "" : $"\n\n{basicModReport}"));
                PackFolderTextBox.Text = ""; ServerFolderBox.Clear(); IncludeWaystonesBox.IsChecked = false; PackNameTextBox.Text = ""; SharedPacksListBox.SelectedItem = null;
                RefreshSharedPacksList(); ShowTrayNotification("ModPack更新完了", "新規パックを共有一覧に登録しました！"); System.Windows.MessageBox.Show("パックを共有に追加しました！");
                if (!string.IsNullOrWhiteSpace(basicModReport))
                    ShowCopyableWindow($"便利・最適化MOD 導入結果 ({newPack.Name})", basicModReport, basicModFailure);
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("パック追加エラー", "共有パックの登録とmanifest作成に失敗しました。", ex, sendToHost: false);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private async void UpdatePack_Click(object sender, RoutedEventArgs e)
        {
            if (SharedPacksListBox.SelectedItem is SharedPack selected)
            {
                if (!PackPathService.IsValidPackName(PackNameTextBox.Text))
                {
                    System.Windows.MessageBox.Show("表示名には、フォルダ区切り・予約名・末尾の空白やピリオドを使用できません。", "パック名エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                int selectedIndex = SharedPacksListBox.SelectedIndex;
                SetBusy("変更をスキャン・適用中..."); BusyOverlay.Visibility = Visibility.Visible;

                string previousFolderPath = selected.FolderPath;
                string previousName = selected.Name;
                int previousMemoryGb = selected.AllocatedMemoryGb;
                var previousInitialSyncOnlyPatterns = selected.InitialSyncOnlyPatterns.ToList();
                int previousPackVersion = selected.PackVersion;

                try
                {

                var changes = new List<string>(); string details = "";

                if (_settings.AutoImportBasicModsOnPackUpdate)
                {
                    SetBusy("便利・最適化MODを導入中...");
                    try
                    {
                        var import = await ImportBasicModsForPackUpdateAsync(
                            PackFolderTextBox.Text, selected.MinecraftVersion, selected.LoaderType);
                        details += import.Report + "\n";
                        if (import.Imported > 0) changes.Add($"・便利・最適化MOD導入: {import.Imported} 件");
                    }
                    catch (Exception ex)
                    {
                        details += $"便利・最適化MOD導入に失敗しました: {ex.Message}\n\n";
                    }
                    SetBusy("変更をスキャン・適用中...");
                }

                if (selected.FolderPath != PackFolderTextBox.Text) changes.Add($"・フォルダ: {selected.FolderPath} → {PackFolderTextBox.Text}");
                if (selected.Name != PackNameTextBox.Text) changes.Add($"・名前: {selected.Name} → {PackNameTextBox.Text}");
                if (selected.AllocatedMemoryGb != (int)MemorySlider.Value) changes.Add($"・メモリ: {selected.AllocatedMemoryGb} GB → {(int)MemorySlider.Value} GB");
                var newConfigPatterns = GetInitialSyncOnlyPatternsFromEditor();
                if (!selected.InitialSyncOnlyPatterns.SequenceEqual(newConfigPatterns, StringComparer.OrdinalIgnoreCase))
                    changes.Add($"・初回限定設定パターン: {string.Join(", ", selected.InitialSyncOnlyPatterns)} → {string.Join(", ", newConfigPatterns)}");

                string hostMPath = Path.Combine(PackFolderTextBox.Text, "manifest_host.json");
                ModpackManifest? oldM = null;
                if (File.Exists(hostMPath)) { try { oldM = JsonSerializer.Deserialize<ModpackManifest>(File.ReadAllText(hostMPath)); } catch { } }

                string packFolder = PackFolderTextBox.Text;
                var tempM = await Task.Run(() => new ManifestBuilder { Progress = new UiProgress(this) }
                    .BuildManifestAsync(packFolder, calculateHash: true, initialSyncOnlyPatterns: newConfigPatterns));
                if (oldM != null)
                {
                    var oldFiles = oldM.Files.ToDictionary(f => f.Path.Replace("\\", "/"), f => f.Hash, StringComparer.OrdinalIgnoreCase);
                    var newFiles = tempM.Files.ToDictionary(f => f.Path.Replace("\\", "/"), f => f.Hash, StringComparer.OrdinalIgnoreCase);
                    var added = newFiles.Where(nf => !oldFiles.ContainsKey(nf.Key)).Select(nf => nf.Key).ToList();
                    var mod = newFiles.Where(nf => oldFiles.ContainsKey(nf.Key) && oldFiles[nf.Key] != nf.Value).Select(nf => nf.Key).ToList();
                    var del = oldFiles.Where(of => !newFiles.ContainsKey(of.Key)).Select(of => of.Key).ToList();
                    if (added.Count > 0) { changes.Add($"・追加ファイル: {added.Count} 件"); details += "[追加]\n" + string.Join("\n", added) + "\n\n"; }
                    if (mod.Count > 0) { changes.Add($"・更新ファイル: {mod.Count} 件"); details += "[更新]\n" + string.Join("\n", mod) + "\n\n"; }
                    if (del.Count > 0) { changes.Add($"・削除ファイル: {del.Count} 件"); details += "[削除]\n" + string.Join("\n", del) + "\n\n"; }
                }
                else
                {
                    changes.Add("・新規にマニフェストファイルを生成します。");
                }

                if (changes.Count == 0)
                {
                    ShowCopyableWindow("配信パックの変更なし", "クライアント用の配信内容に変更はありません。\n" + details, false);
                    return;
                }

                selected.FolderPath = PackFolderTextBox.Text;
                selected.Name = PackNameTextBox.Text;
                selected.AllocatedMemoryGb = (int)MemorySlider.Value;
                selected.InitialSyncOnlyPatterns = newConfigPatterns;
                selected.PackVersion++;

                await SaveHostManifestAsync(selected, false);
                _settingsService.SaveSettings(_settings);
                BusyOverlay.Visibility = Visibility.Collapsed;
                AddHistoryEntry("ホスト更新", selected.Name, $"パックを v{selected.PackVersion} に更新しました。", $"【概要】\n{string.Join("\n", changes)}\n\n{details}");
                RefreshSharedPacksList();

                if (selectedIndex >= 0 && selectedIndex < SharedPacksListBox.Items.Count) SharedPacksListBox.SelectedIndex = selectedIndex;
                ShowTrayNotification("ModPack更新完了", $"「{selected.Name}」のバージョンが v{selected.PackVersion} に上がりました！");
                ShowCopyableWindow($"パック更新完了 (v{selected.PackVersion})", $"以下の更新が行われました。\n\n【概要】\n{string.Join("\n", changes)}\n\n{details}", false);
                }
                catch (Exception ex)
                {
                    selected.FolderPath = previousFolderPath;
                    selected.Name = previousName;
                    selected.AllocatedMemoryGb = previousMemoryGb;
                    selected.InitialSyncOnlyPatterns = previousInitialSyncOnlyPatterns;
                    selected.PackVersion = previousPackVersion;
                    RefreshSharedPacksList();
                    ShowDetailedErrorWindow("パック更新エラー", "共有パックの更新に失敗しました。", ex, sendToHost: false);
                }
                finally
                {
                    BusyOverlay.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void DeletePack_Click(object sender, RoutedEventArgs e) { if (SharedPacksListBox.SelectedItem is SharedPack s) { _settings.SharedPacks.Remove(s); _settingsService.SaveSettings(_settings); RefreshSharedPacksList(); } }

        // ==========================================
        //  便利・最適化MOD 自動導入 (ホスト側・Modrinth / CurseForge)
        // ==========================================
        private void RefreshBasicModList()
        {
            var chosen = BasicModListBox.SelectedItem;
            var entries = _settings.BasicModInstallations;
            BasicModListBox.ItemsSource = entries.Where(e => BasicKind.SelectedIndex switch
            {
                1 => e.Utility, 2 => e.Preset && !e.Utility, 3 => !e.Preset, _ => true
            }).ToList();
            BasicModListBox.SelectedItem = chosen;
            UpdateBasicCount();
        }

        private void UpdateBasicCount()
        {
            var entries = _settings.BasicModInstallations;
            BasicModCount.Text = $"表示 {BasicModListBox.Items.Count} 件   /   全体の有効数 {entries.Count(e => e.Enabled && (e.Client || e.Server))} 件";
        }

        private void BasicKind_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_settings != null && BasicModListBox != null) RefreshBasicModList();
        }

        private static int CountImported(List<BasicModImportResult> results) =>
            results.Count(r => r.Target == ModTarget.Client && r.Changed);

        private static string FormatBasicModImportReport(List<BasicModImportResult> results)
        {
            if (results.Count == 0) return "";

            var sb = new StringBuilder();
            sb.AppendLine($"クライアント {CountImported(results)} 件 / サーバー {results.Count(r => r.Target == ModTarget.Server && r.Changed)} 件を導入");
            foreach (var r in results)
            {
                string status = r.Status switch
                {
                    BasicModImportStatus.Added => "追加",
                    BasicModImportStatus.Replaced => "入替",
                    BasicModImportStatus.AlreadyInstalled => "既存のまま",
                    BasicModImportStatus.Skipped => "スキップ",
                    BasicModImportStatus.NotFound => "該当なし",
                    BasicModImportStatus.Failed => "失敗",
                    _ => "不明"
                };
                sb.Append($"・[{r.Target.Label()} / {status}] {r.ModName}");
                if (r.Side != ModSide.Unknown) sb.Append($" [{r.Side.Label()}]");
                if (!string.IsNullOrWhiteSpace(r.Title) && !r.Title.Equals(r.ModName, StringComparison.OrdinalIgnoreCase))
                    sb.Append($" ({r.Title})");
                if (!string.IsNullOrWhiteSpace(r.FileName)) sb.Append($" → {r.FileName}");
                if (r.Source.Length > 0) sb.Append($"  ({r.Source})");
                if (r.FileSize > 0) sb.Append($" ({FormatBytes(r.FileSize)})");
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(r.Message)) sb.AppendLine($"    {r.Message}");
                foreach (string replaced in r.ReplacedFiles) sb.AppendLine($"    退避: {replaced}");
            }
            return sb.ToString();
        }

        private void AddBasicMod_Click(object sender, RoutedEventArgs e)
        {
            string modName = NewModNameTextBox.Text.Trim();
            if (ModExclusion.IsBlocked(modName))
            {
                System.Windows.MessageBox.Show(ModExclusion.Message, "便利・最適化MOD登録", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (modName.Equals("waystones", StringComparison.OrdinalIgnoreCase))
            {
                IncludeWaystonesBox.IsChecked = true;
                IncludeWaystones_Click(sender, e);
                NewModNameTextBox.Clear();
                return;
            }
            if (modName.Length == 0)
            {
                System.Windows.MessageBox.Show("Mod名を入力してください (例: sodium / lithium / embeddium)。", "便利・最適化MOD登録", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (modName.Length > 80)
            {
                System.Windows.MessageBox.Show("Mod名は80文字以内で入力してください。", "便利・最適化MOD登録", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_settings.BasicModInstallations.Any(entry => entry.ModName.Equals(modName, StringComparison.OrdinalIgnoreCase)))
            {
                System.Windows.MessageBox.Show($"「{modName}」は既に登録されています。", "便利・最適化MOD登録", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_settings.BasicModInstallations.Count >= ModSidePolicy.MaxEntries)
            {
                System.Windows.MessageBox.Show($"便利・最適化MODの登録は{ModSidePolicy.MaxEntries}件までです。不要な登録を削除してください。", "便利・最適化MOD登録", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _settings.BasicModInstallations.Add(new BasicModEntry { ModName = modName, Enabled = true });
            _settingsService.SaveSettings(_settings);
            BasicKind.SelectedIndex = 0;
            RefreshBasicModList();
            BasicModListBox.ScrollIntoView(_settings.BasicModInstallations.Last());
            NewModNameTextBox.Text = string.Empty;
        }

        private void RemoveBasicMod_Click(object sender, RoutedEventArgs e)
        {
            if (BasicModListBox.SelectedItem is BasicModEntry entry)
            {
                _settings.BasicModInstallations.Remove(entry);
                _settingsService.SaveSettings(_settings);
                RefreshBasicModList();
            }
        }

        private void OnBasicModCheckboxClick(object sender, RoutedEventArgs e)
        {
            _settingsService.SaveSettings(_settings);
            UpdateBasicCount();
        }

        private void AutoImportBasicMods_Changed(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            _settings.AutoImportBasicModsOnPackUpdate = AutoImportBasicModsCheckBox.IsChecked == true;
            _settingsService.SaveSettings(_settings);
        }

        private async void ImportBasicMods_Click(object sender, RoutedEventArgs e)
        {
            if (SharedPacksListBox.SelectedItem is not SharedPack selected)
            {
                System.Windows.MessageBox.Show("パック一覧から対象パックを選択してください。", "便利・最適化MOD導入", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!Directory.Exists(selected.FolderPath))
            {
                System.Windows.MessageBox.Show("パックのフォルダが見つかりません。", "便利・最適化MOD導入", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (IncludeWaystonesBox.IsChecked != true && !_settings.BasicModInstallations.Any(entry => entry.Enabled && (entry.Client || entry.Server)))
            {
                System.Windows.MessageBox.Show("便利・最適化MODが登録されていません。Mod名を入力して「追加」してください。", "便利・最適化MOD導入", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int packIndex = SharedPacksListBox.SelectedIndex;
            SetBusy("便利・最適化MODを導入中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                List<BasicModImportResult> results = await ImportBasicModsAsync(
                    selected.FolderPath, selected.MinecraftVersion, selected.LoaderType);
                string report = FormatBasicModImportReport(results);
                int imported = CountImported(results);

                if (imported > 0)
                {
                    selected.PackVersion++;
                    await SaveHostManifestAsync(selected, false);
                    _settingsService.SaveSettings(_settings);
                    AddHistoryEntry(
                        "便利・最適化MOD導入",
                        selected.Name,
                        $"{imported} 件の便利・最適化MODをmodsへ導入し、パックを v{selected.PackVersion} に更新しました",
                        $"フォルダ: {selected.FolderPath}\nMinecraft: {selected.MinecraftVersion} / {selected.LoaderType}\n\n{report}");
                    RefreshSharedPacksList();
                    if (packIndex >= 0 && packIndex < SharedPacksListBox.Items.Count) SharedPacksListBox.SelectedIndex = packIndex;
                    ShowTrayNotification("便利・最適化MOD導入完了", $"「{selected.Name}」を v{selected.PackVersion} に更新しました");
                }

                bool hasFailure = results.Any(r => r.Status == BasicModImportStatus.Failed);
                if (hasFailure)
                {
                    var errors = results.Where(r=>r.Status == BasicModImportStatus.Failed)
                        .Select(r=>$"{r.Target.Label()}  {r.ModName}  {r.Message}");
                    var failure = BuildDiagnostics.Create("便利・最適化MOD導入",
                        $"{selected.Name}   Minecraft {selected.MinecraftVersion} / {selected.LoaderType} {selected.LoaderVersion}",
                        new IOException(string.Join("\n",errors)),report +
                        (imported > 0 ? $"\n配信パックを v{selected.PackVersion} に更新しました。" : "\n配信パックの版は変更していません。"));
                    new BuildFailureWindow(failure) { Owner = this }.ShowDialog();
                    return;
                }
                ShowCopyableWindow(
                    $"便利・最適化MOD 導入結果 ({selected.Name} / {selected.MinecraftVersion}・{selected.LoaderType})",
                    report + (imported > 0
                        ? $"\nパックを v{selected.PackVersion} に更新しました。配信開始(またはクライアントのパック取得)で反映されます。"
                        : "\nクライアントの配信内容に変更がないため、パックバージョンは上げていません。"),
                    hasFailure);
            }
            catch (Exception ex)
            {
                new BuildFailureWindow(BuildDiagnostics.Create("便利・最適化MOD導入",selected.Name,ex,"")) { Owner = this }.ShowDialog();
            }
            finally
            {
                SetBusy("処理中...");
                BusyOverlay.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>パック更新・新規登録時の自動導入。失敗してもパック登録自体は止めない。</summary>
        private async Task<(string Report, int Imported, bool HasFailure)> ImportBasicModsForPackUpdateAsync(
            string packFolder,
            string minecraftVersion,
            string loaderType)
        {
            if (!Directory.Exists(packFolder))
                return ("パックフォルダが見つからないため、便利・最適化MOD導入をスキップしました。", 0, true);

            List<BasicModImportResult> results = await ImportBasicModsAsync(packFolder, minecraftVersion, loaderType);
            return (FormatBasicModImportReport(results), CountImported(results),
                results.Any(r => r.Status == BasicModImportStatus.Failed));
        }

        private async void HostShowPackDetailsButton_Click(object sender, RoutedEventArgs e)
        {
            if (SharedPacksListBox.SelectedItem is SharedPack selected)
            {
                if (!Directory.Exists(selected.FolderPath)) { System.Windows.MessageBox.Show("フォルダが見つかりません。"); return; }
                SetBusy("パック構成をクイック確認中..."); BusyOverlay.Visibility = Visibility.Visible;
                try
                {
                    var manifest = await Task.Run(() =>
                    {
                        var m = new ManifestBuilder { Progress = new UiProgress(this) }.BuildManifestAsync(
                            selected.FolderPath,
                            calculateHash: false,
                            initialSyncOnlyPatterns: selected.InitialSyncOnlyPatterns).Result;
                        m.PackName = selected.Name; m.MinecraftVersion = selected.MinecraftVersion; m.Loader = $"{selected.LoaderType.ToLowerInvariant()}-{selected.LoaderVersion}"; m.AllocatedMemoryGb = selected.AllocatedMemoryGb; return m;
                    });
                    BusyOverlay.Visibility = Visibility.Collapsed; ShowManifestDetailsWindow(manifest);
                }
                catch (Exception ex) { BusyOverlay.Visibility = Visibility.Collapsed; ShowDetailedErrorWindow("パック内容確認エラー", "共有パックの内容を読み取れませんでした。", ex, sendToHost: false); }
            }
        }

        // ==========================================
        //  共有コード (ホスト指定 → クライアント貼り付け)
        //  形式の所有者は PackShareCode。ここで作るのは表示と、通常フローへの接続だけ。
        // ==========================================
        /// <summary>共有コードの接続方式の初期値。Hamachiアドレスがある場合のみHamachiを既定にする。</summary>
        private void InitializeShareCodeMode()
        {
            if (ShareCodeModeComboBox == null) return;

            string? hamachiAddress = HostConnectionService.FindLocalHamachiAddress();
            ShareCodeModeComboBox.SelectedIndex = hamachiAddress != null ? 1 : 0;
            if (ShareCodeResultText != null)
            {
                ShareCodeResultText.Text = hamachiAddress != null
                    ? $"このPCのHamachiアドレス: {hamachiAddress} (Hamachiで作ると {HostConnectionService.BuildHamachiUrl(hamachiAddress)} になります)"
                    : $"このPCにHamachiアドレス(25.x.x.x)が見つからないため、Porthole(参加側の localhost:{HostConnectionService.DefaultPort}) になります。";
            }
        }

        private string GetSelectedShareCodeMode() =>
            (ShareCodeModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString()
            ?? HostConnectionService.NormalizeMode(_settings.ConnectionMode);

        /// <summary>クリップボードは他のアプリと競合して失敗することがあるため、短時間だけリトライする。</summary>
        private static async Task<bool> TrySetClipboardAsync(string text)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetText(text);
                    return true;
                }
                catch (Exception)
                {
                    await Task.Delay(120);
                }
            }
            return false;
        }

        private async void CopyShareCode_Click(object sender, RoutedEventArgs e)
        {
            if (SharedPacksListBox.SelectedItem is not SharedPack pack)
            {
                System.Windows.MessageBox.Show(
                    "配信登録パック一覧で、指定したいパックを選択してください。",
                    "共有コード",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }
            if (!pack.IsSharing)
            {
                System.Windows.MessageBox.Show(
                    $"「{pack.Name}」は共有ONになっていません。一覧のチェックをONにしてください。",
                    "共有コード",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            ModpackManifest? manifest = await HostServer.ReadPublishedManifestAsync(pack);
            if (manifest == null)
            {
                System.Windows.MessageBox.Show(
                    $"「{pack.Name}」の配信manifestが見つかりません。\n\n" +
                    "「新規登録」または「変更の更新」でパックを登録してから共有コードを作ってください。",
                    "共有コード",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string mode = GetSelectedShareCodeMode();
            string url;
            if (HostConnectionService.NormalizeMode(mode) == HostConnectionService.HamachiMode)
            {
                string? address = HostConnectionService.FindLocalHamachiAddress();
                if (address == null)
                {
                    System.Windows.MessageBox.Show(
                        "このPCにHamachiアドレス(25.x.x.x)が見つかりません。\n\n" +
                        "Hamachi接続を確立するか、接続方式をPortholeに変えてから共有コードを作ってください。",
                        "共有コード",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    return;
                }
                url = HostConnectionService.BuildHamachiUrl(address);
            }
            else
            {
                url = HostConnectionService.DefaultPortholeUrl;
            }

            PackShareCode code;
            string codeText;
            try
            {
                code = PackShareCode.Create(mode, url, manifest, pack.Id, DateTime.UtcNow);
                codeText = PackShareCode.ToClipboardText(code);
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("共有コードエラー", "共有コードを作れませんでした。", ex, sendToHost: false, packName: pack.Name);
                return;
            }

            bool copied = await TrySetClipboardAsync(codeText);
            string modeNote = code.Mode == HostConnectionService.HamachiMode
                ? "【クライアント側】Hamachiなら、そのまま貼り付けるだけでこのURLへ接続します。"
                : $"【クライアント側】Portholeは、参加側のPCが自分の localhost:{HostConnectionService.DefaultPort} をPortholeでこのホストへ転送している必要があります。";
            string serverNote = _server == null
                ? "\n[注意] 配信が停止しています。クライアントがダウンロードするには「配信開始」が必要です。"
                : string.Empty;

            if (ShareCodeResultText != null)
            {
                ShareCodeResultText.Text = copied
                    ? $"[{DateTime.Now:HH:mm:ss}] 「{code.PackName}」 v{code.PackVersion} をクリップボードにコピーしました ({HostConnectionService.GetDiagnosticLabel(code.Mode)} {code.Url})"
                    : "クリップボードにコピーできませんでした。下のウィンドウのテキストを自分でコピーしてください。";
            }
            HostResultTextBox.Text += $"[共有コード] {code.PackName} v{code.PackVersion} / {code.Url} / {code.FileCount}ファイル {FormatBytes(code.InitialDownloadBytes)}\n";
            AddHistoryEntry("共有コード", code.PackName, $"共有コードをコピーしました (v{code.PackVersion})", codeText);
            ShowCopyableWindow(
                copied ? "共有コードをクリップボードにコピーしました" : "共有コード(クリップボードコピー失敗)",
                codeText + "\n\n" + modeNote + serverNote);
        }

        private async void ReadShareClipboard_Click(object sender, RoutedEventArgs e)
        {
            string clipboardText;
            try
            {
                clipboardText = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : string.Empty;
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("クリップボードエラー", "クリップボードを読み取れませんでした。", ex, sendToHost: false);
                return;
            }

            if (string.IsNullOrWhiteSpace(clipboardText))
            {
                string message = "クリップボードにテキストがありません。ホストの「これを指定する」でコピーしてください。";
                ShareCodeHintText.Text = message;
                System.Windows.MessageBox.Show(message, "共有コード", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ShareCodeTextBox.Text = clipboardText;
            await ImportFromShareCodeAsync(clipboardText);
        }

        private async void ParseShareCode_Click(object sender, RoutedEventArgs e)
        {
            await ImportFromShareCodeAsync(ShareCodeTextBox.Text);
        }

        /// <summary>
        /// 共有コードを読み、接続方式・URL・パックとバージョンを表示してダウンロードを確認する。
        /// 同意後は通常の流れ(パック取得→差分→同期→起動)をそのまま使う。
        /// </summary>
        private async Task ImportFromShareCodeAsync(string rawText)
        {
            (PackShareCode? code, string? error) = PackShareCode.Parse(rawText);
            if (code == null)
            {
                string reason = error ?? "共有コードを解析できませんでした。";
                ShareCodeHintText.Text = "共有コードを読めません: " + reason;
                ResultTextBox.Text += $"[共有コード] 読み取り失敗: {reason}\n";
                System.Windows.MessageBox.Show(reason, "共有コード", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 共有された接続をUIに反映する(以降の通信は通常操作と同じURL・方式で行う)。
            SetComboBoxValue(ConnectionModeComboBox, code.Mode);
            HostUrlTextBox.Text = code.Url;
            SaveCurrentHostUrl();
            ShareCodeHintText.Text =
                $"共有された接続: {HostConnectionService.GetDiagnosticLabel(code.Mode)} {code.Url} / パック「{code.PackName}」";

            SetBusy("共有パック情報を取得中...");
            BusyOverlay.Visibility = Visibility.Visible;
            SyncClient client = CreateSyncClient();
            ModpackManifest? hostM;
            try { hostM = await client.GetManifestAsync(code.Url, code.PackName); }
            catch (ManifestTrustException ex)
            {
                System.Windows.MessageBox.Show(ex.Message, "署名確認", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            finally { BusyOverlay.Visibility = Visibility.Collapsed; }

            if (hostM == null)
            {
                string reason = client.LastError != null ? $"\n[理由] {client.LastError}" : string.Empty;
                string message =
                    $"共有コードのURL {code.Url} でパック「{code.PackName}」が見つかりません。{reason}\n\n" +
                    HostConnectionService.GetHint(code.Mode) + "\n" +
                    "ホストが配信開始しているかも確認してください。\n\n" +
                    "※ 共有コードのURLを指定したので、他のホストへの自動切替はしていません。";
                ResultTextBox.Text += $"[共有コード] パックが見つかりません: {code.PackName}\n";
                System.Windows.MessageBox.Show(message, "共有パックが見つかりません", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string folder = GetClientPackFolder(code.PackName, hostM);
            bool installed = File.Exists(Path.Combine(folder, "manifest_local.json"));
            long downloadBytes = EstimateDownloadBytes(hostM, folder);

            string versionNote = code.PackVersion > 0 && code.PackVersion != hostM.PackVersion
                ? $" (共有コード作成時 v{code.PackVersion} → 現在 v{hostM.PackVersion})"
                : string.Empty;
            string summary =
                "【ホストが指定したパック】\n" +
                $" 接続方式 : {HostConnectionService.GetDiagnosticLabel(code.Mode)}\n" +
                $" 接続先   : {code.Url}\n" +
                $" パック   : {code.PackName}\n" +
                $" バージョン     : v{hostM.PackVersion}{versionNote}\n" +
                $" MC/ローダー : {hostM.MinecraftVersion} / {hostM.Loader}\n" +
                $" 容量     : {FormatBytes(downloadBytes)}{(installed ? " (導入済みのため差分のみ)" : " (初回導入分)")} \n\n" +
                $"共有されたファイル {code.FileCount} 件 / 配信容量 {FormatBytes(code.InitialDownloadBytes)}\n\n" +
                "このパックをダウンロードしますか？";
            ResultTextBox.Text += $"[共有コード] {code.PackName} v{hostM.PackVersion} / {FormatBytes(downloadBytes)} / {HostConnectionService.GetDiagnosticLabel(code.Mode)} {code.Url}\n";

            if (System.Windows.MessageBox.Show(summary, "共有パックのダウンロード確認", MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
            {
                ResultTextBox.Text += "[共有コード] ダウンロードをキャンセルしました。\n";
                return;
            }

            SelectPackInComboBox(code.PackName, installed);
            await RunPackFlowAsync(code.PackName, skipFreshInstallConfirm: true);
        }

        /// <summary>共有されたパックを一覧に無い場合は追加して選択する(表示Suffixは CleanPackName のものを使う)。</summary>
        private void SelectPackInComboBox(string packName, bool installed)
        {
            foreach (object item in PacksComboBox.Items)
            {
                if (string.Equals(CleanPackName(item.ToString() ?? string.Empty), packName, StringComparison.OrdinalIgnoreCase))
                {
                    PacksComboBox.SelectedItem = item;
                    return;
                }
            }

            string display = packName + (installed ? " (導入済)" : " (未導入)");
            PacksComboBox.Items.Add(display);
            PacksComboBox.SelectedItem = display;
        }

        // ==========================================
        //  クライアント (プレイ) 用処理
        // ==========================================
        private async Task CheckHostStatusAsync()
        {
            string hostUrl = HostUrlTextBox.Text;
            void Unknown()
            {
                McServerStatusIndicator.Text = "MCサーバー: 状態不明";
                McServerStatusIndicator.Foreground = System.Windows.Media.Brushes.LightGray;
                PlayerListText.Visibility = Visibility.Collapsed;
            }

            if (!Uri.TryCreate(hostUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                HostStatusIndicator.Text = "接続先URLを確認してください";
                HostStatusIndicator.Foreground = System.Windows.Media.Brushes.Orange;
                Unknown();
                return;
            }

            string endpoint = hostUrl.TrimEnd('/');
            try
            {
                using var response = await _statusHttpClient.GetAsync($"{endpoint}/appversion");
                response.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException) { MarkOffline(); return; }
            catch (OperationCanceledException) { MarkOffline(); return; }

            void MarkOffline()
            {
                if (hostUrl != HostUrlTextBox.Text) return;
                HostStatusIndicator.Text = "サーバー: オフライン";
                HostStatusIndicator.Foreground = System.Windows.Media.Brushes.Salmon;
                Unknown();
            }

            if (hostUrl != HostUrlTextBox.Text) return;
            HostStatusIndicator.Text = "サーバー: オンライン";
            HostStatusIndicator.Foreground = System.Windows.Media.Brushes.LightGreen;
            try
            {
                using var mcResp = await _statusHttpClient.GetAsync($"{endpoint}/mcserver/status");
                mcResp.EnsureSuccessStatusCode();
                using var statusDocument = JsonDocument.Parse(await mcResp.Content.ReadAsStringAsync());
                if (hostUrl != HostUrlTextBox.Text) return;
                var root = statusDocument.RootElement;
                string? status = root.GetProperty("Status").GetString();
                PlayerListText.Visibility = Visibility.Collapsed;
                if (status == "Running")
                {
                    int online = root.GetProperty("PlayersOnline").GetInt32();
                    int max = root.GetProperty("PlayersMax").GetInt32();
                    string names = string.Join(", ", root.GetProperty("PlayerNames").EnumerateArray().Select(x => x.GetString()));
                    McServerStatusIndicator.Text = $"MCサーバー: 稼働中 ({online}/{max}人)";
                    McServerStatusIndicator.Foreground = System.Windows.Media.Brushes.LightGreen;
                    if (names.Length > 0)
                    {
                        PlayerListText.Text = $"参加中のプレイヤー: {names}";
                        PlayerListText.ToolTip = names;
                        PlayerListText.Visibility = Visibility.Visible;
                    }
                    if (_reservation?.Host==hostUrl) _=Dispatcher.BeginInvoke(new Action(OfferReservedPack));
                    if (_lastMcServerStatus != "Running")
                        ShowTrayNotification("Minecraftサーバー起動完了", "マルチプレイサーバーに参加できます。");
                }
                else
                {
                    McServerStatusIndicator.Text = "MCサーバー: " + (status switch
                    {
                        "Starting" => "起動処理中…",
                        "PingFailed" => "Ping応答なし",
                        "Unresponsive" => "応答停止",
                        "Stopped" => "停止中",
                        _ => "状態不明"
                    });
                    McServerStatusIndicator.Foreground = status == "Starting"
                        ? System.Windows.Media.Brushes.Yellow : System.Windows.Media.Brushes.Salmon;
                }
                _lastMcServerStatus = status ?? "Unknown";
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                if (hostUrl == HostUrlTextBox.Text) Unknown();
            }
            if (hostUrl == HostUrlTextBox.Text) await ReportClientStatusIfDueAsync(endpoint);
        }

        private async Task ReportClientStatusIfDueAsync(string hostUrl)
        {
            if (DateTime.Now - _lastClientStatusReport < TimeSpan.FromSeconds(30)) return;
            _lastClientStatusReport = DateTime.Now;

            string packName = GetSelectedPackName() ?? string.Empty;
            int packVersion = 0;
            try
            {
                string manifestPath = Path.Combine(GetClientPackFolder(packName), "manifest_local.json");
                if (File.Exists(manifestPath))
                {
                    var manifest = JsonSerializer.Deserialize<ModpackManifest>(
                        await File.ReadAllTextAsync(manifestPath));
                    packVersion = manifest?.PackVersion ?? 0;
                }
            }
            catch { }

            await CreateSyncClient().ReportClientStatusAsync(hostUrl, new ClientStatusReport
            {
                ClientId = _settings.ClientId,
                ClientName = _settings.ClientDisplayName,
                LauncherVersion = AppUpdater.CurrentAppVersion,
                PackName = packName,
                PackVersion = packVersion
            });
        }

        private void TrimCompletedDownloadRows()
        {
            var completedRows = ActiveDownloads
                .Where(download => download.IsFinished)
                .OrderBy(download => download.CompletedUtc ?? download.LastUpdatedUtc)
                .ToList();
            int removeCount = completedRows.Count - MaxCompletedDownloadRows;
            if (removeCount <= 0) return;

            foreach (var completedRow in completedRows.Take(removeCount))
                ActiveDownloads.Remove(completedRow);
        }

        private void UpdateHostMonitorSummary()
        {
            if (HostMonitorSummaryText == null ||
                TotalUploadSpeedText == null ||
                ActiveDownloadsEmptyText == null ||
                ClientPackDownloadsEmptyText == null)
            {
                return;
            }

            int activeSessions = ClientPackDownloads.Count(download => !download.IsTerminal);
            int activeTransfers = ActiveDownloads.Count(download => !download.IsFinished);
            int interruptedTransfers = ActiveDownloads.Count(download => download.StatusText == "中断");
            int failedSessions = ClientPackDownloads.Count(download => download.StatusText == "失敗");
            int recentCompleted = ActiveDownloads.Count(download => download.StatusText == "完了") +
                                  ClientPackDownloads.Count(download => download.StatusText == "完了");

            if (interruptedTransfers + failedSessions > 0)
            {
                HostMonitorSummaryText.Text = $"要確認 {interruptedTransfers + failedSessions}件";
                HostMonitorSummaryText.Foreground = System.Windows.Media.Brushes.Salmon;
            }
            else if (activeSessions + activeTransfers > 0)
            {
                HostMonitorSummaryText.Text = $"同期中 {activeSessions}件 / 転送中 {activeTransfers}件";
                HostMonitorSummaryText.Foreground = System.Windows.Media.Brushes.LightGreen;
            }
            else if (recentCompleted > 0)
            {
                HostMonitorSummaryText.Text = $"直近の完了 {recentCompleted}件";
                HostMonitorSummaryText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(115, 215, 255));
            }
            else
            {
                HostMonitorSummaryText.Text = "待機中";
                HostMonitorSummaryText.Foreground = System.Windows.Media.Brushes.Gray;
            }

            double totalSpeed = ActiveDownloads
                .Where(download => !download.IsFinished)
                .Sum(download => download.SpeedBytesPerSec);
            TotalUploadSpeedText.Text = $"総速度: {FormatSpeed(totalSpeed)}";
            ActiveDownloadsEmptyText.Visibility = ActiveDownloads.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            ClientPackDownloadsEmptyText.Visibility = ClientPackDownloads.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void RemoveStaleDownloadRows()
        {
            DateTime now = DateTime.UtcNow;
            foreach (var staleDownload in ActiveDownloads.Where(download =>
                DownloadRowRetentionPolicy.ShouldRemove(
                    download.IsFinished,
                    download.FirstSeenUtc,
                    download.LastUpdatedUtc,
                    download.CompletedUtc,
                    now)).ToList())
            {
                ActiveDownloads.Remove(staleDownload);
            }

            DateTime terminalCutoff = now.AddSeconds(-30);
            DateTime activeCutoff = now.AddMinutes(-5);
            foreach (var stalePack in ClientPackDownloads
                .Where(download =>
                    (download.IsTerminal && download.LastUpdatedUtc < terminalCutoff) ||
                    (!download.IsTerminal && download.LastUpdatedUtc < activeCutoff))
                .ToList())
            {
                ClientPackDownloads.Remove(stalePack);
            }

            UpdateHostMonitorSummary();
        }

        private void ShowConnectedClientsButton_Click(object sender, RoutedEventArgs e)
        {
            _settings = _settingsService.LoadSettings();
            var window = new Window
            {
                Title = "クライアント履歴・表示名設定",
                Width = 920,
                Height = 500,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = System.Windows.Media.Brushes.WhiteSmoke
            };
            var grid = new Grid { Margin = new Thickness(15) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            grid.Children.Add(new TextBlock
            {
                Text = "過去に状態報告したクライアントです。変更した表示名は進捗、転送、通信ログ、受信レポートで使用されます。",
                Foreground = System.Windows.Media.Brushes.Black,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var list = new System.Windows.Controls.ListBox
            {
                Background = System.Windows.Media.Brushes.White,
                Foreground = System.Windows.Media.Brushes.Black
            };
            Grid.SetRow(list, 1);
            grid.Children.Add(list);

            void RefreshClients(KnownClientRecord? selected = null)
            {
                list.ItemsSource = null;
                list.ItemsSource = _settings.KnownClients
                    .OrderByDescending(client => client.LastSeenUtc)
                    .ToList();
                list.SelectedItem = selected;
            }

            var buttons = new WrapPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            var rename = new System.Windows.Controls.Button
            {
                Content = "表示名を変更",
                Width = 110,
                Height = 30,
                Margin = new Thickness(4),
                Background = System.Windows.Media.Brushes.LightGreen
            };
            rename.Click += (_, _) =>
            {
                if (list.SelectedItem is not KnownClientRecord client) return;
                string? newName = PromptForClientDisplayName(client.EffectiveDisplayName);
                if (newName == null) return;
                client.CustomDisplayName = newName;
                _settingsService.SaveSettings(_settings);
                ApplyClientDisplayName(client.ClientId, client.EffectiveDisplayName);
                RefreshClients(client);
            };
            var reset = new System.Windows.Controls.Button
            {
                Content = "PC名へ戻す",
                Width = 100,
                Height = 30,
                Margin = new Thickness(4)
            };
            reset.Click += (_, _) =>
            {
                if (list.SelectedItem is not KnownClientRecord client) return;
                client.CustomDisplayName = string.Empty;
                _settingsService.SaveSettings(_settings);
                ApplyClientDisplayName(client.ClientId, client.EffectiveDisplayName);
                RefreshClients(client);
            };
            var close = new System.Windows.Controls.Button
            {
                Content = "閉じる",
                Width = 75,
                Height = 30,
                Margin = new Thickness(4)
            };
            close.Click += (_, _) => window.Close();
            buttons.Children.Add(rename);
            buttons.Children.Add(reset);
            buttons.Children.Add(close);
            Grid.SetRow(buttons, 2);
            grid.Children.Add(buttons);

            RefreshClients();
            window.Content = grid;
            window.ShowDialog();
        }

        private string? PromptForClientDisplayName(string currentName)
        {
            string? result = null;
            var window = new Window
            {
                Title = "クライアント表示名の変更",
                Width = 440,
                Height = 170,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = System.Windows.Media.Brushes.WhiteSmoke
            };
            var panel = new StackPanel { Margin = new Thickness(15) };
            panel.Children.Add(new TextBlock
            {
                Text = "ホスト画面で使用する表示名を入力してください。",
                Foreground = System.Windows.Media.Brushes.Black,
                Margin = new Thickness(0, 0, 0, 8)
            });
            var input = new System.Windows.Controls.TextBox
            {
                Text = currentName,
                MaxLength = 128,
                Height = 28
            };
            input.SelectAll();
            panel.Children.Add(input);
            var buttons = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            var save = new System.Windows.Controls.Button { Content = "保存", Width = 75, Height = 28, Margin = new Thickness(4) };
            save.Click += (_, _) =>
            {
                string normalized = input.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    System.Windows.MessageBox.Show("表示名を入力してください。");
                    return;
                }
                result = normalized;
                window.Close();
            };
            var cancel = new System.Windows.Controls.Button { Content = "キャンセル", Width = 90, Height = 28, Margin = new Thickness(4) };
            cancel.Click += (_, _) => window.Close();
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            window.Content = panel;
            window.Loaded += (_, _) => input.Focus();
            window.ShowDialog();
            return result;
        }

        private void ApplyClientDisplayName(string clientId, string displayName)
        {
            foreach (var download in ActiveDownloads.Where(download =>
                download.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase)))
            {
                download.ClientName = displayName;
            }
            foreach (var download in ClientPackDownloads.Where(download =>
                download.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase)))
            {
                download.ClientDisplay = displayName;
            }
            UpdateHostMonitorSummary();
        }

        private async void FetchPacksButton_Click(object? sender, RoutedEventArgs? e)
        {
            if (!FetchPacksButton.IsEnabled || _syncCts != null) return;
            SaveCurrentHostUrl();
            string hostUrl = HostUrlTextBox.Text;

            FetchPacksButton.IsEnabled = false;
            var updater = new AppUpdater(_settings.ClientId, _settings.ClientDisplayName);
            var updateResult = await updater.CheckForUpdateAsync(hostUrl);
            if (updateResult == null && updater.LastError != null)
                ResultTextBox.Text += $"[更新チェック] {updater.LastError}\n";

            if (updateResult != null && _syncCts == null && BusyOverlay.Visibility != Visibility.Visible)
            {
                var result = System.Windows.MessageBox.Show(
                    $"ランチャーの新しいバージョン (v{updateResult.NewVersion}) があります。\n\n" +
                    $"【更新内容】\n{updateResult.Changelog}\n\n" +
                    $"今すぐアップデートしてランチャーを再起動しますか？",
                    "ランチャーアップデートのお知らせ",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (result == MessageBoxResult.Yes)
                {
                    ResultTextBox.Text += "最新バージョンのランチャーをダウンロードしています...\n";
                    try
                    {
                        _settings.PendingVersion = updateResult.NewVersion;
                        _settings.PendingChangelog = updateResult.Changelog;
                        AddHistoryEntry("ランチャー更新", "CraftSync Launcher", $"v{updateResult.NewVersion} への更新を開始しました。", updateResult.Changelog);
                        _settingsService.SaveSettings(_settings);

                        var updateProgress = new UiProgress(this, sync: true);
                        BusyOverlay.Visibility = Visibility.Visible;
                        CancelSyncButton.Visibility = Visibility.Visible;
                        _syncCts = new CancellationTokenSource();
                        DisplayProgress(SyncProgressInfo.Stage("更新ファイルの応答を待っています"), true);

                        await updater.DownloadAndApplyUpdateAsync(hostUrl, updateResult, updateProgress, _syncCts.Token);
                        return;
                    }
                    catch (OperationCanceledException) when (_syncCts?.IsCancellationRequested == true)
                    {
                        _settings.PendingVersion = ""; _settings.PendingChangelog = "";
                        _settingsService.SaveSettings(_settings);
                        DisplayProgress(SyncProgressInfo.Stage("更新をキャンセルしました"), true);
                        ResultTextBox.Text += "アップデートがキャンセルされました。\n";
                        BusyOverlay.Visibility = Visibility.Collapsed;
                        CancelSyncButton.Visibility = Visibility.Collapsed;
                        FetchPacksButton.IsEnabled = true;
                        return;
                    }
                    catch (Exception ex)
                    {
                        _settings.PendingVersion = ""; _settings.PendingChangelog = "";
                        _settingsService.SaveSettings(_settings);
                        DisplayProgress(SyncProgressInfo.Stage("更新に失敗しました"), true);
                        ShowDetailedErrorWindow("更新失敗", "ランチャーの自動更新に失敗しました。", ex, sendToHost: true);
                        BusyOverlay.Visibility = Visibility.Collapsed;
                        CancelSyncButton.Visibility = Visibility.Collapsed;
                        FetchPacksButton.IsEnabled = true;
                        return;
                    }
                    finally
                    {
                        _syncCts?.Dispose();
                        _syncCts = null;
                    }
                }
            }

            ResultTextBox.Text += $"{hostUrl} からパックを取得中...\n";
            try
            {
                var syncClient = CreateSyncClient();
                var receivedPacks = await syncClient.GetAvailablePacksAsync(hostUrl);
                var packs = receivedPacks
                    .Where(PackPathService.IsValidPackName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                int ignoredPackCount = receivedPacks.Count - packs.Count;
                if (ignoredPackCount > 0)
                    ResultTextBox.Text += $"フォルダ名として使用できないパック名を {ignoredPackCount} 件除外しました。\n";

                var localEntries = ReadLocalPackEntries();
                var localPacks = localEntries
                    .Select(entry => entry.PackName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                PacksComboBox.Items.Clear();
                foreach (var name in OrderPackNames(packs.Concat(localPacks)))
                {
                    if (packs.Contains(name))
                        PacksComboBox.Items.Add(localPacks.Contains(name) ? $"{name} (導入済)" : $"{name} (未導入)");
                    else
                        PacksComboBox.Items.Add($"{name} (導入済/非公開)");
                }
                if (PacksComboBox.Items.Count > 0) PacksComboBox.SelectedIndex = 0;
                ResultTextBox.Text += $"{packs.Count} 個のパックが見つかりました。\n";

                // 告知板: 前回閲覧より新しい投稿があれば画面とトレイ通知で表示する。
                var announcement = await syncClient.GetAnnouncementAsync(hostUrl);
                if (announcement != null &&
                    !string.IsNullOrWhiteSpace(announcement.Value.Text) &&
                    announcement.Value.AtUtc > _settings.LastAnnouncementAtUtc)
                {
                    _settings.LastAnnouncementAtUtc = announcement.Value.AtUtc;
                    _settingsService.SaveSettings(_settings);
                    string announcementText = announcement.Value.Text;
                    ResultTextBox.Text += $"【ホストからの告知 {announcement.Value.AtUtc.ToLocalTime():yyyy-MM-dd HH:mm}】\n{announcementText}\n";
                    ShowTrayNotification("ホストからの告知", announcementText);
                }
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow(
                    "パック一覧取得エラー",
                    "ホストから配信中のパック一覧を取得できませんでした。",
                    ex,
                    sendToHost: true);
            }
            finally { FetchPacksButton.IsEnabled = true; }
        }

        private void PacksComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (FavoritePackButton == null || _settings == null) return;
            string? packName = GetSelectedPackName();
            bool favorite = packName != null && _settings.FavoritePacks.Contains(packName, StringComparer.OrdinalIgnoreCase);
            FavoritePackButton.Content = favorite ? "お気に入り解除" : "お気に入り";
        }

        private void FavoritePackButton_Click(object sender, RoutedEventArgs e)
        {
            string? packName = GetSelectedPackName();
            if (string.IsNullOrWhiteSpace(packName)) return;
            int existingIndex = _settings.FavoritePacks.FindIndex(name => name.Equals(packName, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0) _settings.FavoritePacks.RemoveAt(existingIndex);
            else _settings.FavoritePacks.Add(packName);
            _settingsService.SaveSettings(_settings);
            ReorderDisplayedPacks(packName);
        }

        private void ReorderDisplayedPacks(string selectedPack)
        {
            var displays = PacksComboBox.Items.Cast<object>().Select(item => item.ToString() ?? string.Empty).ToList();
            var byName = displays.ToDictionary(CleanPackName, StringComparer.OrdinalIgnoreCase);
            PacksComboBox.Items.Clear();
            foreach (var name in OrderPackNames(byName.Keys)) PacksComboBox.Items.Add(byName[name]);
            for (int i = 0; i < PacksComboBox.Items.Count; i++)
            {
                if (CleanPackName(PacksComboBox.Items[i]?.ToString() ?? string.Empty).Equals(selectedPack, StringComparison.OrdinalIgnoreCase))
                {
                    PacksComboBox.SelectedIndex = i;
                    break;
                }
            }
        }

        private static string ApiKeyState() => CurseForgeAccess.Local.HasFile ? "保存済み" :
            string.IsNullOrEmpty(ModDistribution.Key) ? "未登録。Modrinth と手動導入を利用できます。" : "環境変数のキーを使用中";

        private async void CheckKey_Click(object sender,RoutedEventArgs e)
        {
            string input=CurseKey.Password.Trim();
            CurseKey.Clear();
            string? key=input.Length==0 ? ModDistribution.Key : input;
            if(string.IsNullOrEmpty(key)) { KeyState.Text="キーを入力してください。"; return; }
            KeyActions.IsEnabled=CurseKey.IsEnabled=false;
            KeyState.Text="CurseForge API で確認中…";
            try
            {
                bool valid=await CurseForgeAccess.Local.VerifyAsync(new ModMetadataService(),key,input.Length>0,default);
                KeyState.Text=valid ? "認証成功  "+ApiKeyState() : "キーの形式または応答が不正です。保存していません。";
            }
            catch(System.Net.Http.HttpRequestException ex)
            {
                KeyState.Text=$"認証を確認できません。{ex.StatusCode}  保存していません。";
            }
            catch(Exception) { KeyState.Text="接続または保存に失敗しました。通信状態と書き込み権限を確認してください。"; }
            finally { KeyActions.IsEnabled=CurseKey.IsEnabled=true; }
        }

        private void RemoveKey_Click(object sender,RoutedEventArgs e)
        {
            if(!CurseForgeAccess.Local.HasFile) {KeyState.Text=ApiKeyState(); return;}
            if(System.Windows.MessageBox.Show("このユーザーがアプリに保存したキーを削除しますか？","CurseForge",MessageBoxButton.YesNo,
                MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            try { CurseForgeAccess.Local.Remove(); CurseKey.Clear(); KeyState.Text=ApiKeyState(); }
            catch(Exception) { KeyState.Text="保存キーを削除できませんでした。"; }
        }

        private void CopyClientLog_Click(object sender,RoutedEventArgs e)
        {
            if(ResultTextBox.Text.Length==0) return;
            if(BuildFailureWindow.Copy(BuildDiagnostics.Mask(ResultTextBox.Text))) ReuseSummary.Text="ログをコピーしました";
            else ReuseSummary.Text="クリップボードが使用中です";
        }

        private async void HostSources_Click(object sender,RoutedEventArgs e)
        {
            if(SharedPacksListBox.SelectedItem is not SharedPack pack)
            {
                System.Windows.MessageBox.Show("確認する共有パックを選択してください。");
                return;
            }
            SetBusy("配布元とファイルの一致を確認中…");
            BusyOverlay.Visibility=Visibility.Visible;
            try
            {
                var manifest=await Task.Run(async ()=>
                {
                    var m=await new ManifestBuilder().BuildManifestAsync(pack.FolderPath,true,pack.InitialSyncOnlyPatterns);
                    await new ModDistribution(new ModMetadataService()).ResolveAsync(m,pack.FolderPath,ModDistribution.Key,default);
                    return m;
                });
                new DistributionWindow(pack.Name,manifest.Files,host:true){Owner=this}.ShowDialog();
            }
            catch(Exception ex) { ShowDetailedErrorWindow("配布元","配布元を確認できません。",ex,false); }
            finally { BusyOverlay.Visibility=Visibility.Collapsed; }
        }

        private async void ClientSources_Click(object sender,RoutedEventArgs e)
        {
            if(GetSelectedPackName() is not string pack) { System.Windows.MessageBox.Show("パックを選択してください。"); return; }
            SetBusy("MOD の取得先を確認中…");
            BusyOverlay.Visibility=Visibility.Visible;
            try
            {
                var m=await CreateSyncClient().GetManifestAsync(HostUrlTextBox.Text,pack,true);
                new DistributionWindow(pack,m!.Files){Owner=this}.ShowDialog();
            }
            catch(Exception ex) { ShowDetailedErrorWindow("MOD 取得先","取得先を確認できません。",ex,false); }
            finally { BusyOverlay.Visibility=Visibility.Collapsed; }
        }

        private async void ShowPackDetailsButton_Click(object sender, RoutedEventArgs e)
        {
            if (PacksComboBox.SelectedItem == null) return;
            string selectedPack = GetSelectedPackName()!;
            SetBusy("サーバーから情報を取得中..."); BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                var m = await CreateSyncClient().GetManifestAsync(
                        HostUrlTextBox.Text,
                        selectedPack,
                        throwOnError: true);
                BusyOverlay.Visibility = Visibility.Collapsed;
                ShowManifestDetailsWindow(m!);
            }
            catch (Exception ex) { BusyOverlay.Visibility = Visibility.Collapsed; ShowDetailedErrorWindow("パック情報取得エラー", "ホストからパック情報を取得できませんでした。", ex, sendToHost: true, packName: selectedPack); }
        }

        private void ShowManifestDetailsWindow(ModpackManifest manifest)
        {
            string details = $"【{manifest.PackName}】\nMinecraft : {manifest.MinecraftVersion}\nModローダー : {manifest.Loader}\nメモリ : {manifest.AllocatedMemoryGb} GB\n\n";
            var mods = manifest.Files.Where(f => f.Path.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)).ToList();
            if (mods.Count > 0) { details += $"■ 導入Mod ({mods.Count}個)\n"; foreach (var m in mods) details += $" - {Path.GetFileName(m.Path)}\n"; details += "\n"; }
            var taczItems = manifest.Files.Where(f => f.Path.StartsWith("tacz/", StringComparison.OrdinalIgnoreCase)).Select(f => f.Path.Substring(5).Split('/')[0]).Distinct().ToList();
            if (taczItems.Count > 0) { details += $"■ TACZアドオン ({taczItems.Count}個)\n"; foreach (var t in taczItems) details += $" - {t}\n"; details += "\n"; }
            ShowCopyableWindow($"{manifest.PackName} - 詳細", details, false);
        }

        private async void VerifyPackButton_Click(object sender, RoutedEventArgs e)
        {
            string? packName = GetSelectedPackName();
            if (string.IsNullOrWhiteSpace(packName)) return;
            string folder = GetClientPackFolder(packName);
            string localManifestPath = Path.Combine(folder, "manifest_local.json");
            if (!File.Exists(localManifestPath))
            {
                System.Windows.MessageBox.Show("ローカルに導入されていないパックです。");
                return;
            }

            SetBusy("パックを検証中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                var localManifest = JsonSerializer.Deserialize<ModpackManifest>(await File.ReadAllTextAsync(localManifestPath));
                var hostManifest = await CreateSyncClient().GetManifestAsync(HostUrlTextBox.Text, packName);
                var manifest = hostManifest ?? localManifest ?? throw new InvalidDataException("manifestを読み込めませんでした。");
                var result = await VerifyLocalPackAsync(folder, manifest, verifyHash: true);
                ShowVerificationResult(packName, result);
            }
            catch (Exception ex) { ShowDetailedErrorWindow("検証エラー", "ローカルパックの検証に失敗しました。", ex, sendToHost: true, packName: packName); }
            finally { BusyOverlay.Visibility = Visibility.Collapsed; }
        }

        private async void RepairPackButton_Click(object sender, RoutedEventArgs e)
        {
            string? packName = GetSelectedPackName();
            if (string.IsNullOrWhiteSpace(packName)) return;
            string folder = GetClientPackFolder(packName);

            SetBusy("修復対象を検証中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                var hostManifest = await CreateSyncClient().GetManifestAsync(
                    HostUrlTextBox.Text,
                    packName,
                    throwOnError: true)
                    ?? throw new InvalidDataException("ホストのmanifest応答が空です。");
                var result = await VerifyLocalPackAsync(folder, hostManifest, verifyHash: true);
                if (result.IsHealthy)
                {
                    ShowCopyableWindow("修復のみ", "問題は見つかりませんでした。", false);
                    return;
                }

                var targets = result.Missing.Concat(result.Modified).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                string deleteNotice = result.Extra.Count > 0
                    ? $"\n不要ファイル {result.Extra.Count} 件は削除されます。"
                    : string.Empty;
                var confirmation = System.Windows.MessageBox.Show(
                    $"不足 {result.Missing.Count} 件、破損・変更 {result.Modified.Count} 件、不要 {result.Extra.Count} 件が見つかりました。{deleteNotice}\n\n修復を実行しますか？",
                    "修復内容の確認",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirmation != MessageBoxResult.Yes) return;

                BusyOverlay.Visibility = Visibility.Collapsed;
                await ExecuteSyncAndRegisterAsync(
                    HostUrlTextBox.Text,
                    packName,
                    hostManifest,
                    "修復のみ",
                    $"不足 {result.Missing.Count} / 破損 {result.Modified.Count} / 不要 {result.Extra.Count}",
                    targets,
                    launchAfterSyncOverride: false,
                    prepareLauncherAfterSync: false);
            }
            catch (Exception ex) { ShowDetailedErrorWindow("修復エラー", "パックの修復処理に失敗しました。", ex, sendToHost: true, packName: packName); }
            finally { BusyOverlay.Visibility = Visibility.Collapsed; }
        }

        private async Task<PackVerificationResult> VerifyLocalPackAsync(string folder, ModpackManifest manifest, bool verifyHash)
        {
            var result = new PackVerificationResult();
            bool isInitialInstall = !File.Exists(Path.Combine(folder, "manifest_local.json"));
            var files = PackSyncPolicy.GetFilesForSync(manifest, isInitialInstall);
            var expected = files.ToDictionary(f => f.Path.Replace("\\", "/"), StringComparer.OrdinalIgnoreCase);
            var hashClient = new SyncClient();
            int index = 0;

            foreach (var file in expected.Values)
            {
                index++;
                string path = SyncClient.GetSafePath(folder, file.Path);
                if (!File.Exists(path)) result.Missing.Add(file.Path);
                else if (new FileInfo(path).Length != file.Size) result.Modified.Add(file.Path);
                else if (verifyHash && !string.IsNullOrWhiteSpace(file.Hash))
                {
                    string hash = await hashClient.CalculateHashAsync(path);
                    if (!hash.Equals(file.Hash, StringComparison.OrdinalIgnoreCase)) result.Modified.Add(file.Path);
                }

                DisplayProgress(SyncProgressInfo.Files("パックを検証中", index, expected.Count, file.Path), false);
                if (index % 100 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
            }

            SetBusy("不要ファイルを確認中");
            foreach (string actual in EnumerateManagedFiles(folder))
            {
                if (!expected.ContainsKey(actual) && !ModExclusion.Excluded(actual, Path.Combine(folder,actual)) &&
                    !PackSyncPolicy.Folders.Skip(4).Any(dir => actual.StartsWith(dir+"/",StringComparison.OrdinalIgnoreCase)) &&
                    !PackSyncPolicy.IsInitialSyncOnly(actual, manifest))
                {
                    result.Extra.Add(actual);
                }
            }
            return result;
        }

        private static List<string> EnumerateManagedFiles(string folder)
        {
            var result = new List<string>();
            var dirs = PackSyncPolicy.Folders;
            foreach (string dir in dirs)
            {
                string path = Path.Combine(folder, dir);
                if (Directory.Exists(path)) result.AddRange(Directory.GetFiles(path, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace("\\", "/")));
            }
            foreach (string settingFile in PackSyncPolicy.RootInitialSettingFiles)
            {
                if (File.Exists(Path.Combine(folder, settingFile))) result.Add(settingFile);
            }
            return result;
        }

        private void ShowVerificationResult(string packName, PackVerificationResult result)
        {
            var sb = new StringBuilder($"【{packName} 検証結果】\n\n");
            if (result.IsHealthy) sb.AppendLine("問題は見つかりませんでした。");
            if (result.Missing.Count > 0) sb.AppendLine($"不足: {result.Missing.Count}件\n{string.Join("\n", result.Missing)}\n");
            if (result.Modified.Count > 0) sb.AppendLine($"破損・変更: {result.Modified.Count}件\n{string.Join("\n", result.Modified)}\n");
            if (result.Extra.Count > 0) sb.AppendLine($"不要ファイル: {result.Extra.Count}件\n{string.Join("\n", result.Extra)}\n");
            ShowCopyableWindow("検証結果", sb.ToString(), !result.IsHealthy);
        }

        private void DeleteLocalPackButton_Click(object sender, RoutedEventArgs e)
        {
            if (PacksComboBox.SelectedItem == null) return;
            string selectedPack = GetSelectedPackName()!;
            if (System.Windows.MessageBox.Show($"「{selectedPack}」を削除しますか？\n(セーブ等も消去されます)", "削除確認", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            {
                try { string f = GetClientPackFolder(selectedPack); if (Directory.Exists(f)) Directory.Delete(f, true); FetchPacksButton_Click(null, null); System.Windows.MessageBox.Show("削除しました。"); } catch (Exception ex) { ShowDetailedErrorWindow("削除エラー", "ローカルパックを削除できませんでした。", ex, sendToHost: true, packName: selectedPack); }
            }
        }

        private void OpenLocalPackFolder_Click(object sender, RoutedEventArgs e)
        {
            if (PacksComboBox.SelectedItem == null) return;
            string f = GetClientPackFolder(GetSelectedPackName()!);
            if (Directory.Exists(f)) Process.Start(new ProcessStartInfo { FileName = f, UseShellExecute = true }); else System.Windows.MessageBox.Show("フォルダが見つかりません。未導入です。");
        }

        private async void LocalPlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (PacksComboBox.SelectedItem == null) { System.Windows.MessageBox.Show("プレイするパックを選択してください。"); return; }
            await RunPackFlowAsync(GetSelectedPackName()!);
        }

        /// <summary>
        /// 選択パックの通常の流れ(ホストmanifest取得→差分確認→同期→起動)。
        /// 共有コードから導入した場合もここを使う(skipFreshInstallConfirmで導入確認だけを省く)。
        /// </summary>
        private async Task RunPackFlowAsync(string selectedPack, bool skipFreshInstallConfirm = false)
        {
            try { await RunPackFlowCoreAsync(selectedPack, skipFreshInstallConfirm); }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("起動前チェックエラー", "パックの確認に失敗しました。", ex, sendToHost: true, packName: selectedPack);
            }
            finally { BusyOverlay.Visibility = Visibility.Collapsed; }
        }

        private async Task RunPackFlowCoreAsync(string selectedPack, bool skipFreshInstallConfirm)
        {
            SaveCurrentHostUrl();
            string hostUrl = HostUrlTextBox.Text;
            var client = CreateSyncClient();

            SetBusy("サーバーと通信中..."); BusyOverlay.Visibility = Visibility.Visible;
            ModpackManifest? hostM;
            string usedHostUrl = hostUrl;
            try
            {
                (hostM, usedHostUrl) = await GetManifestWithFailoverAsync(client, selectedPack);
            }
            catch (Exception ex)
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                ShowDetailedErrorWindow(
                    "ホスト通信エラー",
                    "ホストからパック情報を取得できませんでした。",
                    ex,
                    sendToHost: false);
                return;
            }
            BusyOverlay.Visibility = Visibility.Collapsed;
            string folder = GetClientPackFolder(selectedPack, hostM);
            string manifestPath = Path.Combine(folder, "manifest_local.json");
            bool isInstalled = File.Exists(manifestPath);

            if (!isInstalled)
            {
                if (hostM == null)
                {
                    string offlineReason = client.LastError != null ? $"\n[理由] {client.LastError}" : "";
                    System.Windows.MessageBox.Show($"サーバーがオフラインのため、未導入のパックをダウンロードできません。{offlineReason}", "ダウンロード不可");
                    return;
                }
                long totalSize = EstimateDownloadBytes(hostM, folder);
                string formattedSize = FormatBytes(totalSize);

                // 共有コード側では既に同意済みなので、同じ確認を二重に聞かない。
                bool installAgreed = skipFreshInstallConfirm ||
                    System.Windows.MessageBox.Show($"【{selectedPack}】が未導入です。\nダウンロード見込み: {formattedSize}\n\nダウンロードしてプレイしますか？", "導入確認", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
                if (installAgreed)
                {
                    await ExecuteSyncAndRegisterAsync(usedHostUrl, selectedPack, hostM, "新規導入", $"ダウンロード見込み: {formattedSize}");
                }
                return;
            }

            ModpackManifest localM;
            try
            {
                localM = JsonSerializer.Deserialize<ModpackManifest>(await File.ReadAllTextAsync(manifestPath))
                    ?? throw new InvalidDataException("ローカルmanifestの内容が空です。");
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("ローカルmanifest読み込みエラー", "ローカルパックのmanifestを読み取れませんでした。", ex, sendToHost: true, packName: selectedPack);
                return;
            }
            if (hostM == null)
            {
                string offlineReason = client.LastError != null ? $"\n[理由] {client.LastError}" : "";
                if (System.Windows.MessageBox.Show($"サーバーがオフラインです。{offlineReason}\nローカルのデータで起動しますか？", "オフライン起動", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) await QuickVerifyAndLaunchAsync(selectedPack, folder, localM, null, usedHostUrl);
                return;
            }

            // 同名で再登録されたパック(実体IDが異なる)を同期前に通知する。
            if (!string.IsNullOrWhiteSpace(localM.PackId) &&
                !string.IsNullOrWhiteSpace(hostM.PackId) &&
                !localM.PackId.Equals(hostM.PackId, StringComparison.OrdinalIgnoreCase))
            {
                ResultTextBox.Text += $"[注意] ホスト側で「{selectedPack}」は再登録されています(パックIDが異なります)。同期するとローカルデータはホストの内容で統一されます。\n";
            }

            SetBusy("アップデートの必要性を検証中..."); BusyOverlay.Visibility = Visibility.Visible;

            var diffProgress = new UiProgress(this);
            var diffResult = await Task.Run(async () =>
            {
                var lFilesQuery = PackSyncPolicy.GetFilesForSync(localM, false);
                var hFilesQuery = PackSyncPolicy.GetFilesForSync(hostM, false);
                var lFiles = lFilesQuery.ToDictionary(f => f.Path.Replace("\\", "/"), f => f.Hash, StringComparer.OrdinalIgnoreCase);
                var hFiles = hFilesQuery.ToDictionary(f => f.Path.Replace("\\", "/"), f => f.Hash, StringComparer.OrdinalIgnoreCase);

                var actualLocalFiles = EnumerateManagedFiles(folder)
                    .Where(path => !PackSyncPolicy.IsInitialSyncOnly(path, hostM))
                    .ToList();

                // Compute differences from the authenticated manifest, never an unsigned /diff response.
                var del = actualLocalFiles.Where(f => !hFiles.ContainsKey(f)).ToList();
                var added = hFiles.Where(hf => !File.Exists(SyncClient.GetSafePath(folder, hf.Key))).Select(hf => hf.Key).ToList();

                var mod = new List<string>();
                int checkedCount = 0;
                foreach (var hf in hFiles)
                {
                    diffProgress.Report(SyncProgressInfo.Files("更新の有無を確認中", checkedCount++, hFiles.Count, hf.Key));
                    string p = SyncClient.GetSafePath(folder, hf.Key);
                    if (!File.Exists(p)) continue;
                    bool changed;
                    if (_settings.ForceStrictHashCheck)
                    {
                        string currentHash = await client.CalculateHashAsync(p);
                        changed = currentHash != hf.Value;
                    }
                    else
                    {
                        changed = lFiles.TryGetValue(hf.Key, out string? h) ? h != hf.Value : true;
                    }

                    if (changed) mod.Add(hf.Key);
                }

                diffProgress.Report(SyncProgressInfo.Files("更新の有無を確認中", checkedCount, hFiles.Count));
                long totalDownloadSize = EstimateDownloadBytes(hostM, folder, added.Concat(mod));

                return new { added, mod, del, totalDownloadSize };
            });

            BusyOverlay.Visibility = Visibility.Collapsed;

            bool hasUpdate = false; var changes = new List<string>(); string details = "";
            if (hostM.MinecraftVersion != localM.MinecraftVersion) { changes.Add($"・MCバージョン変更"); hasUpdate = true; }
            if (hostM.Loader != localM.Loader) { changes.Add($"・ローダー変更"); hasUpdate = true; }

            if (diffResult.added.Count > 0) { changes.Add($"・追加: {diffResult.added.Count}件"); details += "[追加]\n" + string.Join("\n", diffResult.added) + "\n\n"; hasUpdate = true; }
            if (diffResult.mod.Count > 0) { changes.Add($"・更新: {diffResult.mod.Count}件"); details += "[更新]\n" + string.Join("\n", diffResult.mod) + "\n\n"; hasUpdate = true; }
            if (diffResult.del.Count > 0) { changes.Add($"・削除: {diffResult.del.Count}件"); details += "[削除(不要ファイル)]\n" + string.Join("\n", diffResult.del) + "\n\n"; hasUpdate = true; }

            if (!hasUpdate && hostM.PackVersion > localM.PackVersion)
            {
                await WriteJsonAtomicallyAsync(manifestPath, hostM);
                localM = hostM;
            }

            if (hasUpdate)
            {
                if (ShowUpdateConfirmDialog($"アップデート(v{hostM.PackVersion})が必要です！\nダウンロード見込み: {FormatBytes(diffResult.totalDownloadSize)}\n\n【変更概要】\n{string.Join("\n", changes)}", details, diffResult.totalDownloadSize))
                {
                    string historyDetails = $"【変更概要】\n{string.Join("\n", changes)}\n\n{details}";
                    var targetFiles = diffResult.added.Concat(diffResult.mod).ToList();
                    await ExecuteSyncAndRegisterAsync(usedHostUrl, selectedPack, hostM, $"アップデート v{hostM.PackVersion}", historyDetails, targetFiles);
                }
            }
            else
            {
                await QuickVerifyAndLaunchAsync(selectedPack, folder, localM, hostM, usedHostUrl);
            }
        }

        private async Task QuickVerifyAndLaunchAsync(string selectedPack, string folder, ModpackManifest localM, ModpackManifest? hostM, string hostUrl)
        {
            ResultTextBox.Text += "起動前チェックを行っています...\n";
            var targetFiles = PackSyncPolicy.GetFilesForSync(hostM ?? localM, false).ToList();

            var missingFiles = new List<string>();
            var hashClient = new SyncClient();
            BusyOverlay.Visibility = Visibility.Visible;
            int checkedCount = 0;
            foreach (var f in targetFiles)
            {
                DisplayProgress(SyncProgressInfo.Files("起動前チェック中", checkedCount++, targetFiles.Count, f.Path), false);
                if (checkedCount % 100 == 0) await Dispatcher.Yield(DispatcherPriority.Background);
                string path = SyncClient.GetSafePath(folder, f.Path);
                if (!File.Exists(path) || new FileInfo(path).Length != f.Size)
                {
                    missingFiles.Add(f.Path);
                }
                else if (_settings.ForceStrictHashCheck && !string.IsNullOrWhiteSpace(f.Hash))
                {
                    string hash = await hashClient.CalculateHashAsync(path);
                    if (!hash.Equals(f.Hash, StringComparison.OrdinalIgnoreCase)) missingFiles.Add(f.Path);
                }
            }

            BusyOverlay.Visibility = Visibility.Collapsed;
            if (missingFiles.Count > 0)
            {
                if (hostM == null) { System.Windows.MessageBox.Show("ファイルが欠損していますが、サーバーがオフラインのため修復できません。"); return; }
                ResultTextBox.Text += "不足しているファイルを自動修復しています...\n";
                await ExecuteSyncAndRegisterAsync(hostUrl, selectedPack, hostM, "自動修復", "起動前チェックで不足ファイルを修復しました。", missingFiles);
                return;
            }

            try
            {
                await PrepareMinecraftSettingsAsync(folder, hostUrl);
                var launcher = new LauncherService();
                launcher.RegisterProfile(
                    GetLauncherProfileName(selectedPack, localM),
                    folder,
                    GetActualVersionId(localM.Loader, localM.MinecraftVersion),
                    GetFinalMemoryGb(localM.AllocatedMemoryGb));
                StartCrashMonitor(folder, selectedPack);
                launcher.LaunchOfficialLauncher();
                MarkPackRecent(selectedPack);
                ResultTextBox.Text += $"[起動] {selectedPack} を起動しました。\n";
            }
            catch (Exception ex) { ShowDetailedErrorWindow("起動エラー", "Minecraftの起動準備または公式ランチャー起動に失敗しました。", ex, sendToHost: true, packName: selectedPack); }
        }

        private async Task ExecuteSyncAndRegisterAsync(
            string hostUrl,
            string selectedPack,
            ModpackManifest hostManifest,
            string historyAction = "同期完了",
            string historyDetails = "",
            IEnumerable<string>? targetFilePaths = null,
            bool? launchAfterSyncOverride = null,
            bool prepareLauncherAfterSync = true)
        {
            LocalPlayButton.IsEnabled = false;
            CancelSyncButton.Visibility = Visibility.Visible;

            IProgress<SyncProgressInfo> progress = new UiProgress(this, sync: true);
            _activeHost = hostUrl;
            _activePack = selectedPack;
            _lastSyncProgress = null;
            DisplayProgress(SyncProgressInfo.Stage("同期準備中"), true);
            BusyOverlay.Visibility = Visibility.Visible;
            using var operationCts = new CancellationTokenSource();
            _syncCts = operationCts;
            CancellationToken operationToken = operationCts.Token;
            bool filesCommitted = false;
            SyncClient? client = null;

            try
            {
                string clientFolder = GetClientPackFolder(selectedPack, hostManifest);
                Directory.CreateDirectory(clientFolder);
                var targetFilePathList = targetFilePaths?
                    .Select(p => p.Replace("\\", "/"))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                long stagingDownloadBytes = await Task.Run(
                    () => EstimateDownloadBytes(hostManifest, clientFolder, targetFilePathList), operationToken);
                operationToken.ThrowIfCancellationRequested();
                if (!EnsureEnoughFreeSpace(clientFolder, stagingDownloadBytes))
                {
                    DisplayProgress(SyncProgressInfo.Stage("空き容量不足のため同期を中止しました"), true);
                    return;
                }

                _syncPauseController = new SyncPauseController();
                PauseSyncButton.Content = "一時停止";
                PauseSyncButton.Visibility = Visibility.Visible;
                client = CreateSyncClient(_syncPauseController);
                _activeSyncClient = client;
                ReuseSummary.Text="";
                while(true)
                {
                    try
                    {
                        await Task.Run(()=>client.SyncFilesAsync(
                        hostUrl,
                        selectedPack,
                        hostManifest,
                        clientFolder,
                        progress,
                        operationToken,
                        targetFilePathList,
                        verifyExistingFilesByHash: _settings.ForceStrictHashCheck && targetFilePathList == null,
                        deferCompletion: true), operationToken);
                        break;
                    }
                    catch(ManualModsRequired missing)
                    {
                        await client.ReportSyncStateAsync(hostUrl,selectedPack,"確認待ち",missing.Message);
                        if(historyAction=="自動同期")
                            ResultTextBox.AppendText($"[自動同期] {selectedPack} は {missing.Files.Count} 件の手動確認が必要です。MOD 取得先を開いてください。\n");
                        else if(new DistributionWindow(selectedPack,missing.Files,missing.Root){Owner=this}.ShowDialog()==true) continue;
                        DisplayProgress(SyncProgressInfo.Stage("手動導入を保留しました。次回の同期で続けられます。"),true);
                        await client.ReportSyncStateAsync(hostUrl,selectedPack,"キャンセル","手動導入を保留");
                        return;
                    }
                }
                ReuseSummary.Text=$"受信 {FormatBytes(client.ReceivedBytes)}  /  再利用 {client.ReusedJars} 件（{FormatBytes(client.ReusedBytes)}）";

                _syncPauseController.Resume();
                PauseSyncButton.Visibility = Visibility.Collapsed;
                CancelSyncButton.Visibility = Visibility.Collapsed;
                progress = client.CreateSessionProgress(hostUrl, selectedPack, progress);
                string cleanupWarning = string.Empty;
                try
                {
                    await Task.Run(() => client.CleanupObsoleteFiles(clientFolder, hostManifest, progress));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 更新済みファイルは正常なので、ロック中の不要ファイルが残ったことだけを通知する。
                    cleanupWarning = ex.Message;
                }

                progress.Report(SyncProgressInfo.Stage("同期結果を保存中", "保存中"));
                await WriteJsonAtomicallyAsync(Path.Combine(clientFolder, "manifest_local.json"), hostManifest);
                filesCommitted = true;
                ResultTextBox.Text += $"{selectedPack} のファイル同期完了。受信量 {FormatBytes(client.ReceivedBytes)}\n";
                int packIndex = PacksComboBox.Items.Cast<string>().ToList().FindIndex(item => CleanPackName(item) == selectedPack);
                if (packIndex >= 0)
                {
                    bool selected = PacksComboBox.SelectedIndex == packIndex;
                    PacksComboBox.Items[packIndex] = $"{selectedPack} (導入済)";
                    if (selected) PacksComboBox.SelectedIndex = packIndex;
                }
                if (!string.IsNullOrEmpty(cleanupWarning))
                    ResultTextBox.Text += $"[注意] 一部の不要ファイルは使用中のため残りました。次回同期時に再試行します。\n{cleanupWarning}\n";
                operationToken.ThrowIfCancellationRequested();
                bool shouldLaunch = prepareLauncherAfterSync && (launchAfterSyncOverride ?? _settings.AutoLaunchAfterSync);

                async Task CompleteAsync(string message)
                {
                    CancelSyncButton.Visibility = Visibility.Collapsed;
                    if (cleanupWarning.Length > 0) message += " 一部の不要ファイルが残りました。";
                    progress.Report(SyncProgressInfo.Stage(message, "完了"));
                    ShowTrayNotification("Mod同期完了", message);
                    await client.ReportSyncStateAsync(hostUrl, selectedPack, "完了", message);
                }

                if (!prepareLauncherAfterSync)
                {
                    AddHistoryEntry("同期", selectedPack, historyAction, historyDetails, client.ReceivedBytes, false);
                    await CompleteAsync($"「{selectedPack}」のファイル修復が完了しました。");
                    ResultTextBox.Text += "ファイル修復のみ完了しました。ゲーム環境やランチャーは変更していません。\n";
                    return;
                }

                CancelSyncButton.Visibility = Visibility.Visible;
                progress.Report(SyncProgressInfo.Stage("ゲームの設定を準備中", "起動準備中"));
                await PrepareMinecraftSettingsAsync(clientFolder, hostUrl);

                string expectedId = GetActualVersionId(hostManifest.Loader, hostManifest.MinecraftVersion);
                if (!Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "versions", expectedId)))
                {
                    int requiredJavaMajorVersion = GetRequiredJavaMajorVersion(hostManifest.MinecraftVersion);
                    var loader = ParseLoader(hostManifest.Loader);
                    progress.Report(SyncProgressInfo.Stage("Javaのバージョンを確認中", "Java確認中"));
                    var javaService = new JavaService();
                    if (!await javaService.IsJavaVersionOrHigherInstalledAsync(requiredJavaMajorVersion, operationToken))
                    {
                        BusyOverlay.Visibility = Visibility.Collapsed;
                        if (System.Windows.MessageBox.Show($"Modローダーの導入に必要な「Java {requiredJavaMajorVersion} 以上」が見つかりませんでした。\nアプリ専用のJava環境を自動でダウンロードして構築しますか？", "Java環境不足", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                        {
                            progress.Report(SyncProgressInfo.Stage("Javaの配信元に接続中", "Java準備中"));
                            BusyOverlay.Visibility = Visibility.Visible;
                            await javaService.DownloadAndExtractJavaAsync(progress, requiredJavaMajorVersion, operationToken);
                        }
                        else operationCts.Cancel();
                    }

                    operationToken.ThrowIfCancellationRequested();
                    progress.Report(SyncProgressInfo.Stage("ローダーの配信元に接続中", "ローダー準備中"));
                    BusyOverlay.Visibility = Visibility.Visible;
                    var inst = new LoaderInstallerService { Progress = progress };

                    if (loader.Type.Equals(LoaderInfoService.Fabric, StringComparison.OrdinalIgnoreCase))
                        await inst.InstallFabricAsync(hostManifest.MinecraftVersion, loader.Version, operationToken);
                    else if (loader.Type.Equals(LoaderInfoService.Forge, StringComparison.OrdinalIgnoreCase))
                        await inst.InstallForgeAsync(hostManifest.MinecraftVersion, loader.Version, operationToken);
                    else
                        await inst.InstallNeoForgeAsync(hostManifest.MinecraftVersion, loader.Version, operationToken);
                }

                operationToken.ThrowIfCancellationRequested();
                progress.Report(SyncProgressInfo.Stage("ランチャーにプロフィールを登録中", "登録中"));
                CancelSyncButton.Visibility = Visibility.Collapsed;

                var launcher = new LauncherService();
                launcher.RegisterProfile(
                    GetLauncherProfileName(selectedPack, hostManifest),
                    clientFolder,
                    expectedId,
                    GetFinalMemoryGb(hostManifest.AllocatedMemoryGb));
                MarkPackRecent(selectedPack);
                if (shouldLaunch)
                {
                    progress.Report(SyncProgressInfo.Stage("公式ランチャーを起動中", "起動中"));
                    StartCrashMonitor(clientFolder, selectedPack);
                    launcher.LaunchOfficialLauncher();
                }
                else
                {
                    ResultTextBox.Text += "同期後の自動起動はオフです。公式ランチャーのプロフィール登録まで完了しました。\n";
                }
                AddHistoryEntry("同期", selectedPack, historyAction, historyDetails, client.ReceivedBytes, shouldLaunch);
                await CompleteAsync(shouldLaunch ? $"「{selectedPack}」を同期し、公式ランチャーを起動しました。"
                    : $"「{selectedPack}」の同期とプロフィール登録が完了しました。");
            }
            catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
            {
                DisplayProgress(SyncProgressInfo.Stage(filesCommitted ? "ファイル同期済み・起動準備をキャンセルしました" : "同期をキャンセルしました"), true);
                if (client != null)
                    await client.ReportSyncStateAsync(hostUrl, selectedPack, "キャンセル", "クライアントが同期をキャンセルしました。");
                BusyOverlay.Visibility = Visibility.Collapsed;
                CancelSyncButton.Visibility = Visibility.Collapsed;
                if (filesCommitted)
                {
                    ResultTextBox.Text += "ファイル同期は完了し、その後の起動準備をキャンセルしました。\n";
                    System.Windows.MessageBox.Show("ファイル同期は完了しています。Java・ローダー準備やゲーム起動は中断しました。", "中断完了", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    ResultTextBox.Text += "同期ダウンロードがキャンセルされました。\n";
                    System.Windows.MessageBox.Show("同期を中断しました。途中までのファイルは次回から再開可能です。", "中断完了", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                DisplayProgress(SyncProgressInfo.Stage(filesCommitted ? "ファイル同期済み・起動準備に失敗しました" : "同期に失敗しました"), true);
                if (client != null)
                    await client.ReportSyncStateAsync(hostUrl, selectedPack, "失敗", ex.Message);
                BusyOverlay.Visibility = Visibility.Collapsed;
                CancelSyncButton.Visibility = Visibility.Collapsed;
                ShowDetailedErrorWindow("同期エラー", "パックの同期、Java・ローダー準備、またはランチャー登録に失敗しました。", ex, sendToHost: true, packName: selectedPack);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                CancelSyncButton.Visibility = Visibility.Collapsed;
                if (ReferenceEquals(_syncCts, operationCts)) _syncCts = null;
                _syncPauseController?.Resume();
                _syncPauseController = null;
                _activeSyncClient = null;
                PauseSyncButton.Visibility = Visibility.Collapsed;
                LocalPlayButton.IsEnabled = true;
            }
        }

        private static string GetLauncherProfileName(string packName, ModpackManifest manifest) =>
            packName;

        private void CancelSyncButton_Click(object sender, RoutedEventArgs e)
        {
            if (_syncCts != null)
            {
                _syncPauseController?.Resume();
                DisplayProgress(SyncProgressInfo.Stage("キャンセル処理中…"), true);
                PauseSyncButton.Visibility = CancelSyncButton.Visibility = Visibility.Collapsed;
                _syncCts.Cancel();
            }
        }

        // ==========================================
        //  設定・診断・UI制御関連
        // ==========================================
        private void OverrideMemory_Changed(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            _settings.OverrideHostMemory = OverrideMemoryCheckBox.IsChecked == true;
            ClientMemorySlider.IsEnabled = _settings.OverrideHostMemory;
            if (_settings.OverrideHostMemory) _settings.ClientAllocatedMemoryGb = (int)ClientMemorySlider.Value;
            _settingsService.SaveSettings(_settings);
        }

        private void ClientMemorySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_settings == null) return;
            _settings.ClientAllocatedMemoryGb = (int)ClientMemorySlider.Value;
            _settingsService.SaveSettingsDebounced(_settings);
        }

        private void AutoLaunchAfterSync_Changed(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            _settings.AutoLaunchAfterSync = AutoLaunchAfterSyncCheckBox.IsChecked == true;
            _settingsService.SaveSettings(_settings);
        }

        private void ShowHistoryButton_Click(object sender, RoutedEventArgs e)
        {
            if (_settings.SyncHistory == null || _settings.SyncHistory.Count == 0)
            {
                ShowCopyableWindow("同期・更新履歴", "履歴はまだありません。", false);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine("【同期・更新履歴】");
            sb.AppendLine();
            foreach (var item in _settings.SyncHistory.Take(100))
            {
                sb.AppendLine($"[{item.Timestamp}] {item.Action} - {item.PackName}");
                if (!string.IsNullOrWhiteSpace(item.Summary)) sb.AppendLine(item.Summary);
                if (item.DownloadBytes > 0) sb.AppendLine($"ダウンロード量: {FormatBytes(item.DownloadBytes)}");
                if (item.Action == "同期") sb.AppendLine($"同期後自動起動: {(item.AutoLaunched ? "ON" : "OFF")}");
                if (!string.IsNullOrWhiteSpace(item.Details))
                {
                    sb.AppendLine("詳細:");
                    sb.AppendLine(item.Details.Trim());
                }
                sb.AppendLine();
            }

            ShowCopyableWindow("同期・更新履歴", sb.ToString(), false);
        }

        private void AddHistoryEntry(string action, string packName, string summary, string details = "", long downloadBytes = 0, bool autoLaunched = false)
        {
            _settings.SyncHistory ??= new List<SyncHistoryEntry>();
            _settings.SyncHistory.Insert(0, new SyncHistoryEntry
            {
                Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Action = action,
                PackName = packName,
                Summary = summary,
                Details = details,
                DownloadBytes = downloadBytes,
                AutoLaunched = autoLaunched
            });

            while (_settings.SyncHistory.Count > 100) _settings.SyncHistory.RemoveAt(_settings.SyncHistory.Count - 1);
            _settingsService.SaveSettings(_settings);
        }

        private long EstimateDownloadBytes(ModpackManifest manifest, string localRootPath, IEnumerable<string>? targetFilePaths = null)
        {
            bool isInitialInstall = !File.Exists(Path.Combine(localRootPath, "manifest_local.json"));
            var files = PackSyncPolicy.GetFilesForSync(manifest, isInitialInstall);
            var explicitTargets = targetFilePaths?
                .Select(p => p.Replace("\\", "/"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (explicitTargets != null) files = files.Where(f => explicitTargets.Contains(f.Path.Replace("\\", "/")));

            long total = 0;
            string stagingRoot = Path.Combine(localRootPath, ".craftsync-staging");
            foreach (var file in files)
            {
                string localPath = SyncClient.GetSafePath(localRootPath, file.Path);
                bool needsSync = explicitTargets != null || !File.Exists(localPath) || new FileInfo(localPath).Length != file.Size;
                if (!needsSync) continue;

                string stagingPath = SyncClient.GetSafePath(stagingRoot, file.Path);
                long stagedBytes = File.Exists(stagingPath) ? new FileInfo(stagingPath).Length : 0;
                if (stagedBytes > file.Size)
                {
                    total += file.Size;
                }
                else if (stagedBytes < file.Size)
                {
                    total += file.Size - stagedBytes;
                }
            }
            return total;
        }

        private bool EnsureEnoughFreeSpace(string targetFolder, long downloadBytes)
        {
            if (downloadBytes <= 0) return true;

            try
            {
                string fullPath = Path.GetFullPath(targetFolder);
                string? root = Path.GetPathRoot(fullPath);
                if (string.IsNullOrEmpty(root)) return true;

                var drive = new DriveInfo(root);
                if (!drive.IsReady) return true;

                long bufferBytes = Math.Max(512L * 1024 * 1024, downloadBytes / 10);
                long requiredBytes = downloadBytes + bufferBytes;
                if (drive.AvailableFreeSpace >= requiredBytes) return true;

                string message =
                    "空き容量が不足しています。\n\n" +
                    $"保存先: {targetFolder}\n" +
                    $"必要なダウンロード量: {FormatBytes(downloadBytes)}\n" +
                    $"安全のための余裕: {FormatBytes(bufferBytes)}\n" +
                    $"必要な空き容量: {FormatBytes(requiredBytes)}\n" +
                    $"現在の空き容量: {FormatBytes(drive.AvailableFreeSpace)}";
                ResultTextBox.Text += "[容量不足] 同期を中止しました。\n";
                ShowDetailedErrorWindow(
                    "空き容量不足",
                    "パック同期に必要な空き容量がありません。",
                    new IOException(message),
                    sendToHost: true);
                return false;
            }
            catch (Exception ex)
            {
                ResultTextBox.Text += $"空き容量チェックをスキップしました: {ex.Message}\n";
                return true;
            }
        }

        private async void PauseSyncButton_Click(object sender, RoutedEventArgs e)
        {
            if (_syncPauseController == null || _syncCts == null) return;
            bool pause = !_syncPauseController.IsPaused;
            if (pause) _syncPauseController.Pause();
            else _syncPauseController.Resume();
            PauseSyncButton.Content = pause ? "再開" : "一時停止";
            var current = _lastSyncProgress ?? SyncProgressInfo.Stage("同期中");
            DisplayProgress(pause ? current with { Message = "一時停止中", SpeedBytesPerSec = 0 } : current, true);
            if (_activeSyncClient != null)
                await _activeSyncClient.ReportSyncStateAsync(_activeHost, _activePack,
                    pause ? "一時停止" : current.Status, pause ? "同期を一時停止しました。" : current.Message);
        }

        private async void RunDiagnosticButton_Click(object sender, RoutedEventArgs e)
        {
            string hostUrl = HostConnectionService.NormalizeUrl(HostUrlTextBox.Text);
            HostUrlTextBox.Text = hostUrl;
            if (string.IsNullOrEmpty(hostUrl)) return;

            RunDiagnosticButton.IsEnabled = false;
            SetBusy("ネットワークの接続診断を実行中...\n(数秒かかります)");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                string report = await new DiagnosticService { Progress = new UiProgress(this) }.RunDiagnosticsAsync(
                    hostUrl,
                    GetSelectedConnectionMode());
                ShowCopyableWindow("接続診断", report, false);
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("接続診断エラー", "ホストへの接続診断を実行できませんでした。", ex, sendToHost: true);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                RunDiagnosticButton.IsEnabled = true;
            }
        }
        private async void ExportDiagnosticButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "診断情報ZIPの保存先",
                Filter = "ZIPファイル (*.zip)|*.zip",
                FileName = $"CraftSync_Diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.zip"
            };
            if (dialog.ShowDialog() != true) return;

            ExportDiagnosticButton.IsEnabled = false;
            SetBusy("診断情報ZIPを作成中...");
            BusyOverlay.Visibility = Visibility.Visible;
            try
            {
                string hostUrl = HostConnectionService.NormalizeUrl(HostUrlTextBox.Text);
                HostUrlTextBox.Text = hostUrl;
                await new DiagnosticService { Progress = new UiProgress(this) }.ExportDiagnosticZipAsync(dialog.FileName, hostUrl, _settings, ResultTextBox.Text, HostResultTextBox.Text);
                System.Windows.MessageBox.Show("診断情報ZIPを作成しました。", "完了", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { ShowDetailedErrorWindow("診断ZIP作成エラー", "診断ZIPの作成に失敗しました。", ex, sendToHost: true); }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                ExportDiagnosticButton.IsEnabled = true;
            }
        }
        private void ChangeClientFolderButton_Click(object sender, RoutedEventArgs e) { var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "クライアント保存先を選択" }; if (dialog.ShowDialog() == true) { _settings.ClientInstancesFolder = dialog.FolderName; _settingsService.SaveSettings(_settings); ClientFolderTextBox.Text = dialog.FolderName; FetchPacksButton_Click(null, null); } }
        private void MaxKbpsTextBox_TextChanged(object sender, TextChangedEventArgs e) { if (_settings != null && int.TryParse(MaxKbpsTextBox.Text, out int kbps)) { _settings.MaxDownloadSpeedKbps = kbps; _settingsService.SaveSettingsDebounced(_settings); } }

        private void ParallelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_settings == null || ParallelComboBox.SelectedItem == null) return;
            string? val = (ParallelComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
            if (int.TryParse(val, out int parallel))
            {
                _settings.MaxParallelDownloads = parallel;
                _settingsService.SaveSettings(_settings);
            }
        }

        private void ForceStrictHashCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            _settings.ForceStrictHashCheck = ForceStrictHashCheckCheckBox.IsChecked == true;
            _settingsService.SaveSettings(_settings);
        }

        private bool ShowUpdateConfirmDialog(string summary, string details, long totalDownloadSize)
        {
            bool doUpdate = false;
            var win = new Window { Title = "更新が必要です", Width = 450, Height = 280, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, Background = System.Windows.Media.Brushes.WhiteSmoke };
            var sp = new StackPanel { Margin = new Thickness(15) };
            sp.Children.Add(new TextBlock { Text = summary, Margin = new Thickness(0, 0, 0, 15), TextWrapping = TextWrapping.Wrap, FontSize = 13, FontWeight = FontWeights.Bold });

            var bp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            string actionText = _settings.AutoLaunchAfterSync ? "同期して起動" : "同期のみ";
            var b1 = new System.Windows.Controls.Button { Content = actionText, Width = 110, Height = 30, Margin = new Thickness(5), Background = System.Windows.Media.Brushes.LightGreen }; b1.Click += (s, e) => { doUpdate = true; win.Close(); };
            var b2 = new System.Windows.Controls.Button { Content = "詳細を見る", Width = 110, Height = 30, Margin = new Thickness(5) }; b2.Click += (s, e) => ShowCopyableWindow("変更詳細", details, false);
            var b3 = new System.Windows.Controls.Button { Content = "キャンセル", Width = 90, Height = 30, Margin = new Thickness(5) }; b3.Click += (s, e) => win.Close();
            bp.Children.Add(b1); bp.Children.Add(b2); bp.Children.Add(b3); sp.Children.Add(bp); win.Content = sp; win.ShowDialog();
            return doUpdate;
        }

        private void ShowCopyableWindow(string title, string message, bool isError = false)
        {
            var win = new Window { Title = title, Width = 550, Height = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this, Background = System.Windows.Media.Brushes.WhiteSmoke };
            var grid = new Grid { Margin = new Thickness(10) }; grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            if (isError) { var lbl = new TextBlock { Text = "エラーが発生しました (コピー可):", Foreground = System.Windows.Media.Brushes.Red, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 10) }; Grid.SetRow(lbl, 0); grid.Children.Add(lbl); }
            var tb = new System.Windows.Controls.TextBox { Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
            Grid.SetRow(tb, 1); grid.Children.Add(tb); win.Content = grid; win.ShowDialog();
        }

        private void ShowDetailedErrorWindow(
            string title,
            string operation,
            Exception exception,
            bool sendToHost,
            string? packName = null)
        {
            string selectedPack = packName ?? GetSelectedPackName() ?? string.Empty;
            string hostUrl = HostUrlTextBox.Text.Trim();
            string details = ClientReportService.BuildDetailedError(
                operation,
                exception,
                hostUrl,
                _settings.ClientDisplayName,
                selectedPack);

            ShowCopyableWindow(title, details, true);
            if (sendToHost)
            {
                var payload = new ClientReportPayload
                {
                    ReportType = "Error",
                    ClientId = _settings.ClientId,
                    ClientName = _settings.ClientDisplayName,
                    LauncherVersion = AppUpdater.CurrentAppVersion,
                    PackName = selectedPack,
                    OccurredAtUtc = DateTime.UtcNow,
                    Summary = operation,
                    Log = details
                };
                _ = SendClientReportAndShowReceiptAsync(hostUrl, payload);
            }
        }

        private async Task SendClientReportAndShowReceiptAsync(
            string hostUrl,
            ClientReportPayload payload)
        {

            try
            {
                var service = new ClientReportService();
                ReportReceipt receipt = await service.SendAsync(
                    hostUrl,
                    payload);
                string receiptDetails = ClientReportService.FormatReceipt(receipt, payload);
                await Dispatcher.InvokeAsync(() =>
                {
                    string label = payload.ReportType.Equals("Crash", StringComparison.OrdinalIgnoreCase)
                        ? "クラッシュレポート"
                        : "エラーログ";
                    ResultTextBox.Text += $"[{label}送信] {receipt.HostName} ({receipt.HostIp}) / ID: {receipt.ReportId}\n";
                    ShowTrayNotification(
                        $"{label}送信完了",
                        $"{receipt.HostName} ({receipt.HostIp}) へ送信しました。",
                        System.Windows.Forms.ToolTipIcon.Info);
                    ShowCopyableWindow($"{label}送信完了", receiptDetails, false);
                });
            }
            catch (Exception sendException)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    string failure =
                        $"ホストへのレポート送信に失敗しました。\n" +
                        $"送信先URL: {hostUrl}\n" +
                        $"原因: {sendException.GetType().Name}: {sendException.Message}\n\n" +
                        "元のエラー内容はこの端末上に表示済みです。ホストが配信中か、ホストとクライアントが同じバージョンか確認してください。";
                    ResultTextBox.Text += $"[レポート送信失敗] {sendException.Message}\n";
                    ShowCopyableWindow("レポート送信失敗", failure, false);
                });
            }
        }

        public void HandleUnhandledUiException(Exception exception)
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            CancelSyncButton.Visibility = Visibility.Collapsed;
            ShowDetailedErrorWindow(
                "予期しないランチャーエラー",
                "画面処理中に捕捉されていないエラーが発生しました。処理を中断しました。",
                exception,
                sendToHost: true);
        }

        private async Task PrepareMinecraftSettingsAsync(string clientFolder, string hostUrl)
        {
            try
            {
                string address = await MinecraftServerList.UpdateAsync(clientFolder,hostUrl);
                ResultTextBox.AppendText($"[マルチプレイ] IKs   {address}\n");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                ResultTextBox.AppendText($"[注意] IKs を登録できませんでした。既存のサーバー一覧を維持します。{ex.Message}\n");
            }
            await EnsureLanguageSettingAsync(clientFolder);
        }

        private async Task EnsureLanguageSettingAsync(string clientFolder, string langCode = "ja_jp")
        {
            string p = Path.Combine(clientFolder, "options.txt");
            if (!File.Exists(p)) { await File.WriteAllTextAsync(p, $"lang:{langCode}\n"); }
            else
            {
                var lines = await File.ReadAllLinesAsync(p); bool found = false;
                for (int i = 0; i < lines.Length; i++) { if (lines[i].StartsWith("lang:", StringComparison.OrdinalIgnoreCase)) { lines[i] = $"lang:{langCode}"; found = true; break; } }
                if (!found) { var list = lines.ToList(); list.Add($"lang:{langCode}"); await File.WriteAllLinesAsync(p, list); } else await File.WriteAllLinesAsync(p, lines);
            }
        }

        private void StartCrashMonitor(string packFolder, string packName)
        {
            string hostUrl = HostUrlTextBox.Text;
            var startedUtc=DateTime.UtcNow;
            string crashDir = SyncClient.GetSafePath(packFolder, "crash-reports");
            if (!Directory.Exists(crashDir)) Directory.CreateDirectory(crashDir);

            _crashWatcher?.Dispose();
            _crashWatcher = new FileSystemWatcher(crashDir, "*.txt") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime };
            _crashWatcher.Created += async (s, e) =>
            {
                try
                {
                    var path=SyncClient.GetSafePath(packFolder,Path.Combine("crash-reports",Path.GetFileName(e.FullPath)));
                    string? logContent = await ReadCrashReportWhenStableAsync(path);
                    var latest=await CrashReports.LatestAsync(packFolder,startedUtc);
                    if(string.IsNullOrWhiteSpace(logContent)) logContent="[クラッシュレポートの読み取りが完了しませんでした]";
                    var payload = new ClientReportPayload
                    {
                        ReportType = "Crash",
                        ClientId = _settings.ClientId,
                        ClientName = _settings.ClientDisplayName,
                        LauncherVersion = AppUpdater.CurrentAppVersion,
                        PackName = packName,
                        OccurredAtUtc = DateTime.UtcNow,
                        Summary = $"Minecraftのクラッシュを検知しました: {Path.GetFileName(e.FullPath)}",
                        LatestLog = latest,
                        Log = logContent
                    };
                    await SendClientReportAndShowReceiptAsync(hostUrl, payload);
                }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() => ResultTextBox.Text += $"クラッシュログの送信に失敗しました: {ex.Message}\n");
                }
            };
            _crashWatcher.EnableRaisingEvents = true;
        }

        private static async Task<string?> ReadCrashReportWhenStableAsync(string path)
        {
            long previousLength = -1;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(500);
                try
                {
                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        8192,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);

                    if (stream.Length == 0 || stream.Length != previousLength)
                    {
                        previousLength = stream.Length;
                        continue;
                    }

                    return await CrashReports.ReadAsync(stream,true);
                }
                catch (IOException)
                {
                    // Minecraftがまだ書き込み中なら、少し待って再試行する。
                }
            }

            return null;
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1024 * 1024 * 1024) return $"{(double)bytes / 1024 / 1024 / 1024:F2} GB";
            if (bytes >= 1024 * 1024) return $"{(double)bytes / 1024 / 1024:F1} MB";
            if (bytes >= 1024) return $"{(double)bytes / 1024:F0} KB";
            return $"{bytes} B";
        }

        // ★追加: 通信速度(Bytes/sec)を G, M, K, B/s の単位に自動フォーマット
        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec >= 1024.0 * 1024.0 * 1024.0) return $"{bytesPerSec / 1024.0 / 1024.0 / 1024.0:F2} GB/s";
            if (bytesPerSec >= 1024.0 * 1024.0) return $"{bytesPerSec / 1024.0 / 1024.0:F1} MB/s";
            if (bytesPerSec >= 1024.0) return $"{bytesPerSec / 1024.0:F0} KB/s";
            return $"{bytesPerSec:F0} B/s";
        }

        private void HostMonitorExpander_Expanded(object sender, RoutedEventArgs e)
        {
            if (_settingsService == null || _settings == null) return;
            _settings.HostMonitorExpanded = true;
            _settingsService.SaveSettings(_settings);
        }

        private void HostMonitorExpander_Collapsed(object sender, RoutedEventArgs e)
        {
            if (_settingsService == null || _settings == null) return;
            _settings.HostMonitorExpanded = false;
            _settingsService.SaveSettings(_settings);
        }

        private void HostMonitorTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.Source != HostMonitorTabControl || _settingsService == null || _settings == null) return;
            _settings.HostMonitorSelectedTab = Math.Clamp(HostMonitorTabControl.SelectedIndex, 0, 2);
            _settingsService.SaveSettings(_settings);
        }

        /// <summary>
        /// 現在のホストURLでmanifestを取得し、失敗時は最近接続したホストURLで順に再試行する。
        /// 戻り値の UsedUrl が成功したURL。全滅時は (null, 現在のURL)。
        /// </summary>
        private async Task<(ModpackManifest? Manifest, string UsedUrl)> GetManifestWithFailoverAsync(
            SyncClient client,
            string packName)
        {
            string primary = HostConnectionService.NormalizeUrl(HostUrlTextBox.Text);
            ModpackManifest? manifest = await client.GetManifestAsync(primary, packName);
            if (manifest != null) return (manifest, primary);

            foreach (string url in _settings.RecentHostUrls)
            {
                if (string.IsNullOrWhiteSpace(url)) continue;
                if (string.Equals(url, primary, StringComparison.OrdinalIgnoreCase)) continue;
                if (client.Trust.RegisteredId(primary) is not { } id || client.Trust.RegisteredId(url) != id) continue;
                manifest = await client.GetManifestAsync(url, packName);
                if (manifest != null)
                {
                    ResultTextBox.Text += $"[接続] {primary} が応答しなかったため、最近のホスト {url} を使用しました。\n";
                    return (manifest, url);
                }
            }
            return (null, primary);
        }

        /// <summary>
        /// 定期自動同期。設定間隔が経過した時に、導入済みパックのうち
        /// ホスト側 PackVersion が新しいものを1件だけ同期する(自動起動はしない)。
        /// </summary>
        private async Task AutoSyncTickAsync()
        {
            if (_isShuttingDown || _autoSyncRunning) return;
            if (_settings == null || !_settings.AutoSyncEnabled) return;
            if (_syncCts != null || !LocalPlayButton.IsEnabled || BusyOverlay.Visibility == Visibility.Visible) return;
            if (DateTime.UtcNow - _lastAutoSyncUtc < TimeSpan.FromMinutes(_settings.AutoSyncIntervalMinutes)) return;
            _lastAutoSyncUtc = DateTime.UtcNow;

            _autoSyncRunning = true;
            try
            {
                string hostUrl = HostConnectionService.NormalizeUrl(HostUrlTextBox.Text);
                SyncClient client = CreateSyncClient();
                foreach (var entry in ReadLocalPackEntries())
                {
                    (ModpackManifest? hostM, string usedUrl) = await GetManifestWithFailoverAsync(client, entry.PackName);
                    if (hostM == null) continue;

                    string folder = GetClientPackFolder(entry.PackName, hostM);
                    string localManifestPath = Path.Combine(folder, "manifest_local.json");
                    if (!File.Exists(localManifestPath)) continue;

                    ModpackManifest? localM;
                    try
                    {
                        localM = JsonSerializer.Deserialize<ModpackManifest>(
                            await File.ReadAllTextAsync(localManifestPath));
                    }
                    catch
                    {
                        continue;
                    }
                    if (localM == null || hostM.PackVersion <= localM.PackVersion) continue;

                    if (_syncCts != null || BusyOverlay.Visibility == Visibility.Visible || _isShuttingDown) return;
                    ResultTextBox.Text += $"[自動同期] {entry.PackName} v{localM.PackVersion}→v{hostM.PackVersion} を同期します。\n";
                    await ExecuteSyncAndRegisterAsync(
                        usedUrl,
                        entry.PackName,
                        hostM,
                        "自動同期",
                        $"定期同期により v{localM.PackVersion} → v{hostM.PackVersion} を適用しました。",
                        null,
                        launchAfterSyncOverride: false,
                        prepareLauncherAfterSync: true);
                    break; // 1サイクルは1パックだけ(回線を占有しすぎない)
                }
            }
            catch (Exception ex)
            {
                ResultTextBox.Text += $"[自動同期] 失敗しました: {ex.Message}\n";
            }
            finally
            {
                _autoSyncRunning = false;
            }
        }

        private void PostAnnouncementButton_Click(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            string text = AnnouncementTextBox.Text.Trim();
            if (string.IsNullOrEmpty(text))
            {
                System.Windows.MessageBox.Show("告知文を入力してください。");
                return;
            }
            _settings.HostAnnouncement = text;
            _settings.HostAnnouncementAtUtc = DateTime.UtcNow;
            _settingsService.SaveSettings(_settings);
            HostResultTextBox.Text += $"[{DateTime.Now:HH:mm:ss}] 告知板を投稿しました: {text}\n";
            ShowTrayNotification("告知板", "クライアントへ通知されます。");
        }

        private void OpenReportsFolderButton_Click(object sender, RoutedEventArgs e)
        {
            string directory = _server?.ReportsDirectory ?? System.IO.Path.Combine(_settingsService.DataDirectory, "reports");
            try
            {
                System.IO.Directory.CreateDirectory(directory);
                Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowDetailedErrorWindow("フォルダ表示エラー", "レポートフォルダを開けませんでした。", ex, sendToHost: false);
            }
        }

        private void AutoSyncEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (_settings == null) return;
            _settings.AutoSyncEnabled = AutoSyncEnabledCheckBox.IsChecked == true;
            _settingsService.SaveSettings(_settings);
            if (_settings.AutoSyncEnabled)
                ResultTextBox.Text += $"[自動同期] 有効化(毎 {_settings.AutoSyncIntervalMinutes}分、導入済みパックの更新を同期します。自動起動はしません)。\n";
        }

        private void AutoSyncMinutes_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_settings == null) return;
            if (int.TryParse(AutoSyncMinutesTextBox.Text, out int minutes) && minutes >= 1)
            {
                _settings.AutoSyncIntervalMinutes = Math.Clamp(minutes, 1, 1440);
                _settingsService.SaveSettingsDebounced(_settings);
            }
        }

        private void CopyHostLogButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(HostResultTextBox.Text)) return;
            try { System.Windows.Clipboard.SetText(HostResultTextBox.Text); } catch { }
        }

        private void ClearHostLogButton_Click(object sender, RoutedEventArgs e)
        {
            HostResultTextBox.Clear();
        }

        private void HostResultTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
        }
    }
}
