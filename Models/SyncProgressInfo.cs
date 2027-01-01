namespace IKsCraftSyncLauncher.Models;

// 数値は現在の工程だけを表す。総量を取得できない間は割合を表示しない。
public sealed record SyncProgressInfo
{
    public string Message { get; init; } = "";
    public string CurrentFileName { get; init; } = "";
    public long BytesDownloaded { get; init; }
    public long TotalBytes { get; init; }
    public int CompletedFiles { get; init; }
    public int TotalFiles { get; init; }
    public double SpeedBytesPerSec { get; init; }
    public string Status { get; init; } = "処理中";
    public bool IsIndeterminate => Status != "完了" && TotalBytes <= 0 && TotalFiles <= 0;
    public double Percentage => Status == "完了" ? 100
        : TotalBytes > 0 ? Ratio(BytesDownloaded, TotalBytes)
        : TotalFiles > 0 ? Ratio(CompletedFiles, TotalFiles) : 0;

    private static double Ratio(long done, long total) => Math.Clamp(100d * done / total, 0, 100);

    public static SyncProgressInfo Stage(string message, string status = "処理中") =>
        new() { Status = status, Message = message };

    public static SyncProgressInfo Files(string message, int completed, int total, string file = "", string? status = null) =>
        new() { Status = status ?? message, Message = message, CurrentFileName = file,
                CompletedFiles = completed, TotalFiles = total };

    public static SyncProgressInfo Transfer(string message, long bytes, long? length, double seconds, string file = "") =>
        new() { Status = "ダウンロード中", Message = message, CurrentFileName = file,
                BytesDownloaded = bytes, TotalBytes = length ?? 0,
                SpeedBytesPerSec = seconds > 0 ? bytes / seconds : 0 };
}
