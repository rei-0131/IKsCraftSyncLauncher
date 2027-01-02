using System;

namespace IKsCraftSyncLauncher.Models
{
    public sealed class ClientReportPayload
    {
        public string ReportType { get; set; } = "Error";
        public string ClientId { get; set; } = string.Empty;
        public string ClientName { get; set; } = string.Empty;
        public string LauncherVersion { get; set; } = string.Empty;
        public string PackName { get; set; } = string.Empty;
        public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
        public string Summary { get; set; } = string.Empty;
        public string Log { get; set; } = string.Empty;
        public string LatestLog { get; set; } = string.Empty;
        public string Cause { get; set; } = string.Empty;
        public string Advice { get; set; } = string.Empty;
    }

    public sealed class ReportReceipt
    {
        public string ReportId { get; set; } = string.Empty;
        public string ReportType { get; set; } = string.Empty;
        public string HostName { get; set; } = string.Empty;
        public string HostIp { get; set; } = string.Empty;
        public DateTime ReceivedAtUtc { get; set; }
    }

    public sealed class ClientSyncProgressReport
    {
        public string SessionId { get; set; } = string.Empty;
        public string ClientId { get; set; } = string.Empty;
        public string ClientName { get; set; } = string.Empty;
        public string PackName { get; set; } = string.Empty;
        public string CurrentFileName { get; set; } = string.Empty;
        public long BytesDownloaded { get; set; }
        public long TotalBytes { get; set; }
        public int CompletedFiles { get; set; }
        public int TotalFiles { get; set; }
        public double SpeedBytesPerSec { get; set; }
        public bool IsIndeterminate { get; set; }
        public double Percentage { get; set; }
        public string Status { get; set; } = "同期中";
        public string Detail { get; set; } = string.Empty;
    }
}
