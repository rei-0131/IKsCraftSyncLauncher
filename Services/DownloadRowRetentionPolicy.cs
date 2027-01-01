using System;

namespace IKsCraftSyncLauncher.Services
{
    public static class DownloadRowRetentionPolicy
    {
        public static readonly TimeSpan MinimumVisibleTime = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan CompletedRetention = TimeSpan.FromSeconds(3);
        public static readonly TimeSpan ActiveStaleTimeout = TimeSpan.FromSeconds(30);

        public static bool ShouldRemove(
            bool isFinished,
            DateTime firstSeenUtc,
            DateTime lastUpdatedUtc,
            DateTime? completedUtc,
            DateTime nowUtc)
        {
            if (!isFinished)
                return nowUtc - lastUpdatedUtc >= ActiveStaleTimeout;

            DateTime completion = completedUtc ?? lastUpdatedUtc;
            return nowUtc - firstSeenUtc >= MinimumVisibleTime &&
                   nowUtc - completion >= CompletedRetention;
        }
    }
}
