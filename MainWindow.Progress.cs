using System.Windows;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher;

public partial class MainWindow
{
    private SyncProgressInfo? _lastSyncProgress;
    private string _activePack = "", _activeHost = "";

    // 多数の小ファイルで UI スレッドに古い通知を積み上げない。
    private sealed class UiProgress(MainWindow window, bool sync = false) : IProgress<SyncProgressInfo>
    {
        private SyncProgressInfo? _pending;

        public void Report(SyncProgressInfo value)
        {
            if (window.Dispatcher.CheckAccess())
            {
                Interlocked.Exchange(ref _pending, null);
                Show(value);
            }
            else if (Interlocked.Exchange(ref _pending, value) == null)
            {
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (Interlocked.Exchange(ref _pending, null) is { } latest) Show(latest);
                }));
            }
        }

        private void Show(SyncProgressInfo info)
        {
            if (sync && (window._syncCts == null || window._syncCts.IsCancellationRequested)) return;
            if (sync) window._lastSyncProgress = info;
            if (sync && window._syncPauseController?.IsPaused == true) return;
            window.DisplayProgress(info, sync);
        }
    }

    private void SetBusy(string message) => DisplayProgress(SyncProgressInfo.Stage(message), false);

    private void DisplayProgress(SyncProgressInfo info, bool sync)
    {
        var metrics = new List<string>();
        if (info.TotalFiles > 0) metrics.Add($"{info.CompletedFiles:N0} / {info.TotalFiles:N0} 件");
        if (info.TotalBytes > 0) metrics.Add($"{FormatBytes(info.BytesDownloaded)} / {FormatBytes(info.TotalBytes)}");
        else if (info.BytesDownloaded > 0) metrics.Add($"{FormatBytes(info.BytesDownloaded)} 受信済み");
        if (info.SpeedBytesPerSec > 0)
        {
            metrics.Add(FormatSpeed(info.SpeedBytesPerSec));
            if (info.TotalBytes > info.BytesDownloaded)
            {
                double seconds = (info.TotalBytes - info.BytesDownloaded) / info.SpeedBytesPerSec;
                if (seconds < TimeSpan.MaxValue.TotalSeconds)
                    metrics.Add($"受信残り約 {TimeSpan.FromSeconds(Math.Ceiling(seconds)):g}");
            }
        }
        if (!info.IsIndeterminate) metrics.Add($"{Math.Floor(info.Percentage)}%");

        BusyOverlayText.Text = info.Message;
        BusyFileText.Text = info.CurrentFileName;
        BusyFileText.Visibility = info.CurrentFileName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BusyMetricsText.Text = string.Join("   ·   ", metrics);
        BusyMetricsText.Visibility = metrics.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BusyProgressBar.Visibility = info.IsIndeterminate ? Visibility.Collapsed : Visibility.Visible;
        BusyProgressBar.Value = info.Percentage;

        if (!sync) return;
        ProgressMessageText.Text = info.Message + (metrics.Count > 0 ? "    " + BusyMetricsText.Text : "");
        SyncProgressBar.Value = info.Percentage;
        SyncProgressBar.Visibility = BusyProgressBar.Visibility;
        if (info.Status is "反映中" or "復元中")
        {
            PauseSyncButton.Visibility = Visibility.Collapsed;
            CancelSyncButton.Visibility = Visibility.Collapsed;
        }
    }
}
