using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace IKsCraftSyncLauncher.Services
{
    /// <summary>
    /// 日別ローリングのホストログ。UIログと同じ内容を常時書き込み可能な
    /// データフォルダへ残し、限定ネットワーク運用でも後から出来事を追えるようにする。
    /// </summary>
    public sealed class HostFileLogger
    {
        private readonly string _logDirectory;
        private readonly object _syncRoot = new();
        private DateTime _lastPruneUtc = DateTime.MinValue;
        private const int RetentionDays = 14;

        public HostFileLogger(string dataDirectory)
        {
            _logDirectory = Path.Combine(dataDirectory, "logs");
        }

        public string LogDirectory => _logDirectory;

        public void Log(string line)
        {
            lock (_syncRoot)
            {
                try
                {
                    Directory.CreateDirectory(_logDirectory);
                    File.AppendAllText(
                        Path.Combine(_logDirectory, $"host-{DateTime.Now:yyyyMMdd}.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");

                    if (DateTime.UtcNow - _lastPruneUtc > TimeSpan.FromHours(6))
                    {
                        _lastPruneUtc = DateTime.UtcNow;
                        Prune();
                    }
                }
                catch
                {
                    // ログ記録の失敗は要求処理の結果に影響させない。
                }
            }
        }

        private void Prune()
        {
            DateTime cutoff = DateTime.Now.Date.AddDays(-RetentionDays);
            foreach (string file in Directory.GetFiles(_logDirectory, "host-*.log"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Length <= "host-".Length) continue;
                if (DateTime.TryParseExact(
                        name["host-".Length..],
                        "yyyyMMdd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out DateTime date) && date < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
    }
}
