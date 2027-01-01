using System.Diagnostics;
using System.IO;
using IKsCraftSyncLauncher.Models;

namespace IKsCraftSyncLauncher.Services;

internal static class ProgressCopy
{
    // バッファごとの UI 更新を避け、開始、約100msごと、書き込み完了時に通知する。
    public static async Task CopyAsync(Stream input, Stream output, long? length,
        IProgress<SyncProgressInfo>? progress, string message, CancellationToken token,
        long maxBytes = long.MaxValue, string? verifyFile = null)
    {
        var clock = Stopwatch.StartNew();
        long written = 0, last = 0;
        void Report()
        {
            if (progress == null) return;
            var info = SyncProgressInfo.Transfer(message, written, length, clock.Elapsed.TotalSeconds);
            progress.Report(verifyFile == null ? info : info with
            {
                CurrentFileName = verifyFile, Status = "検証中", SpeedBytesPerSec = 0
            });
        }

        Report();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (read > maxBytes - written || written + read > length)
                throw new InvalidDataException("受信データが許容サイズを超えています。");
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            written += read;
            if (clock.ElapsedMilliseconds - last < 100) continue;
            last = clock.ElapsedMilliseconds;
            Report();
        }
        if (length.HasValue && written != length.Value)
            throw new EndOfStreamException("受信データが不足しています。");
        await output.FlushAsync(token).ConfigureAwait(false);
        Report();
    }
}
