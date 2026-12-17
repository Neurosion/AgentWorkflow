using AgentWorkflow.Application.Files;
using Shouldly;

namespace AgentWorkflow.Tests.Files;

// Holds a file's append lock on a dedicated thread. A named mutex is recursive per thread, so holding it on the test
// thread would let TryAppend re-enter and pass. abandon: the thread exits still owning it.
internal sealed class HeldAppendLock : IDisposable
{
    private readonly ManualResetEventSlim _release = new();
    private readonly Thread _thread;
    private Mutex? _mutex;

    public HeldAppendLock(string path, bool abandon = false)
    {
        var name = SharedAppend.MutexNameFor(path);
        using var acquired = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            // Not disposed here: closing the last handle would delete the mutex instead of abandoning it.
            _mutex = new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
            _mutex.WaitOne();
            acquired.Set();
            if (abandon)
            {
                return;
            }

            _release.Wait();
            _mutex.ReleaseMutex();
        })
        { IsBackground = true };
        _thread.Start();
        acquired.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        if (abandon)
        {
            _thread.Join();
        }
    }

    public void Dispose()
    {
        _release.Set();
        _thread.Join();
        _mutex?.Dispose();
        _release.Dispose();
    }
}
