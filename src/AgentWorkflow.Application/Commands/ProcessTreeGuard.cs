using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentWorkflow.Application.Commands;

// Children must not outlive this process. Windows: a kill-on-close job object, so even a hard kill of this
// process takes them down. Elsewhere: a ProcessExit hook, which covers normal exit and Ctrl-C but not SIGKILL.
internal static class ProcessTreeGuard
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    private static readonly object Gate = new();
    private static readonly HashSet<Process> Live = [];
    private static nint job;
    private static bool hooked;

    public static void Watch(Process process)
    {
        lock (Gate)
        {
            if (!hooked)
            {
                hooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAll();
            }

            if (OperatingSystem.IsWindows())
            {
                job = job != 0 ? job : CreateJob();
                if (job != 0)
                {
                    AssignProcessToJobObject(job, process.Handle);
                }
            }

            Live.Add(process);
        }
    }

    public static void Forget(Process process)
    {
        lock (Gate)
        {
            Live.Remove(process);
        }
    }

    internal static void KillAll()
    {
        Process[] all;
        lock (Gate)
        {
            all = [.. Live];
        }

        foreach (var process in all)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                // Already gone.
            }
        }
    }

    private static nint CreateJob()
    {
        var handle = CreateJobObject(0, null);
        if (handle == 0)
        {
            return 0;
        }

        var info = new JobExtendedLimit { BasicLimitInformation = new JobBasicLimit { LimitFlags = KillOnJobClose } };
        var size = Marshal.SizeOf<JobExtendedLimit>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            return SetInformationJobObject(handle, ExtendedLimitInformation, buffer, (uint)size) ? handle : 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObject(nint attributes, string? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, nint info, uint size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);
}
