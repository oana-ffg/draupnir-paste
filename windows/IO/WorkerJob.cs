using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Draupnir;

// A new unnamed, non-inheritable job for each decoder. The parent holds the sole job handle.
// Attach before writing untrusted input. This limits lifetime, not the worker's access rights.
internal static class WorkerJob
{
    internal static void Stop(Action kill, Func<bool> exited, Action<Exception> failed)
    {
        try { kill(); }
        // TerminateProcess can lose a race with exit. Recheck only for an expected
        // termination error. The process may have exited since the runtime checked.
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception { NativeErrorCode: 5 } && exited()) { return; }
        catch (Exception ex) { failed(ex); }
    }

    internal static SafeFileHandle Attach(Process child)
    {
        const int ExtendedLimitInformation = 9;
        const uint KillOnJobClose = 0x2000;
        var job = CreateJobObjectW(0, 0);
        try
        {
            var limits = new ExtendedLimits { Basic = new() { Flags = KillOnJobClose } };
            if (job.IsInvalid || !SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()) ||
                !AssignProcessToJobObject(job, child.SafeHandle))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal nuint MinWorkingSet, MaxWorkingSet;
        internal uint ActiveProcessLimit;
        internal nuint Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits limits, int size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle child);
}
