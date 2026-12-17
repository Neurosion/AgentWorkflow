namespace AgentWorkflow.Stores.Obsidian;

// Obsidian's console CLI mishandles concurrent `eval` calls on one app: a call can print a "Received CLI command [...]" echo before its result,
// print nothing, or (not ruled out) get another call's reply. One call at a time per vault: a semaphore inside this process, a named mutex
// across processes (other AgentWorkflow servers, other users of the same vault). Waiting for the gate is bounded by the caller's token only;
// the per-call timeout starts after the gate is held.
internal static class ObsidianCliGate
{
    private static readonly SemaphoreSlim InProcess = new(1, 1);

    public static async Task<IAsyncDisposable> Enter(string? vault, CancellationToken ct)
    {
        await InProcess.WaitAsync(ct);
        try
        {
            var mutexName = MutexName(vault);
            var lease = await MutexLease.Acquire(mutexName, ct);
            var result = new Held(lease);
            return result;
        }
        catch
        {
            InProcess.Release();
            throw;
        }
    }

    internal static string MutexName(string? vault)
    {
        var key = string.IsNullOrWhiteSpace(vault) ? "active" : vault.Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16];
        var result = $"AgentWorkflow.ObsidianCli.{hash}";
        return result;
    }

    private sealed class Held(MutexLease lease) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await lease.Release();
            }
            finally
            {
                InProcess.Release();
            }
        }
    }

    // A Mutex belongs to the thread that took it, and an async caller resumes on other threads, so one dedicated thread takes it,
    // waits for the release signal, and releases it.
    private sealed class MutexLease
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new(false);
        private Thread? _owner;

        public static async Task<MutexLease> Acquire(string name, CancellationToken ct)
        {
            var lease = new MutexLease();
            var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lease._owner = new Thread(() => lease.Own(name, acquired, ct)) { IsBackground = true, Name = "obsidian-cli-gate" };
            lease._owner.Start();
            await acquired.Task;
            return lease;
        }

        public Task Release()
        {
            _release.Set();
            return _released.Task;
        }

        private void Own(string name, TaskCompletionSource acquired, CancellationToken ct)
        {
            using var mutex = new Mutex(false, name);
            var held = false;
            try
            {
                while (!held)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        held = mutex.WaitOne(TimeSpan.FromMilliseconds(200));
                    }
                    catch (AbandonedMutexException)
                    {
                        // The previous owner's process died while holding it; the mutex is ours now.
                        held = true;
                    }
                }

                acquired.TrySetResult();
                _release.Wait();
            }
            catch (Exception e)
            {
                acquired.TrySetException(e);
            }
            finally
            {
                if (held) mutex.ReleaseMutex();
                _released.TrySetResult();
            }
        }
    }
}
