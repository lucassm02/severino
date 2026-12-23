using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Severino.Core.Discovery;

/// <summary>
/// Ties a long-running tool (kubectl port-forward, docker events) to Severino: Windows ends it
/// when Severino ends, even killed. A port-forward left behind would hold its local ports, and
/// the next Severino could never start its own.
/// </summary>
internal static partial class ChildProcesses
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    // Never closed: Windows closes it with the process, which is what ends the children.
    private static readonly IntPtr Job = CreateJob();

    public static void EndWithSeverino(Process process)
    {
        if (Job == IntPtr.Zero)
            return;
        try
        {
            AssignProcessToJobObject(Job, process.Handle);
        }
        catch (InvalidOperationException)
        {
            // Ended already.
        }
    }

    private static IntPtr CreateJob()
    {
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero)
            return job;
        var limits = new ExtendedLimits { LimitFlags = KillOnJobClose };
        return SetInformationJobObject(job, ExtendedLimitInformation, in limits, (uint)Marshal.SizeOf<ExtendedLimits>()) ? job : IntPtr.Zero;
    }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION, with the nested structs laid flat.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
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
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(IntPtr job, int informationClass, in ExtendedLimits information, uint length);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
