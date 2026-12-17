using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;

namespace AgentWorkflow.Application.Files;

// One whole line appended at end of file, safe against other handles, instances and processes writing the same file.
// FileMode.Append is emulated by .NET (seek to EOF at open, then write at a tracked offset), so concurrent handles
// overwrite each other. Windows: an AppendData-only handle makes the OS place every write at EOF atomically.
// Elsewhere: a per-file named mutex, shared across sessions but only by the current user, serialises open and write.
internal static class SharedAppend
{
    private const string Prefix = "AgentWorkflow.Append.";

    // True: line written whole at EOF. False: lock wait exceeded, nothing written. Open/write failures propagate.
    // maxWait is unused on Windows, which never waits.
    public static bool TryAppend(string path, ReadOnlySpan<byte> line, TimeSpan maxWait)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows())
        {
            AppendAtomically(path, line);
            return true;
        }

        using var mutex = new Mutex(false, MutexNameFor(path), new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });
        try
        {
            if (!mutex.WaitOne(maxWait))
            {
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous holder died mid-write; ownership passed to this thread. A torn line is skipped by readers.
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1);
            stream.Write(line);
        }
        finally
        {
            mutex.ReleaseMutex();
        }

        return true;
    }

    // Hashing keeps the name short and free of path separators; full-path normalisation makes every spelling of one
    // file share one lock.
    public static string MutexNameFor(string path) =>
        Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));

    [SupportedOSPlatform("windows")]
    private static void AppendAtomically(string path, ReadOnlySpan<byte> line)
    {
        using var stream = new FileInfo(path).Create(FileMode.OpenOrCreate, FileSystemRights.AppendData, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None, null);
        stream.Write(line);
    }
}
