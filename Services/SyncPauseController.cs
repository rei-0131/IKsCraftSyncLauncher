using System;
using System.Threading;
using System.Threading.Tasks;

namespace IKsCraftSyncLauncher.Services
{
    public sealed class SyncPauseController
    {
        private readonly object _syncRoot = new();
        private TaskCompletionSource<bool> _resumeSource = CompletedSource();

        public bool IsPaused { get; private set; }

        public void Pause()
        {
            lock (_syncRoot)
            {
                if (IsPaused) return;
                IsPaused = true;
                _resumeSource = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Resume()
        {
            TaskCompletionSource<bool>? source = null;
            lock (_syncRoot)
            {
                if (!IsPaused) return;
                IsPaused = false;
                source = _resumeSource;
            }
            source.TrySetResult(true);
        }

        public async Task WaitIfPausedAsync(CancellationToken cancellationToken)
        {
            Task waitTask;
            lock (_syncRoot)
            {
                if (!IsPaused) return;
                waitTask = _resumeSource.Task;
            }
            await waitTask.WaitAsync(cancellationToken);
        }

        private static TaskCompletionSource<bool> CompletedSource()
        {
            var source = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult(true);
            return source;
        }
    }
}
