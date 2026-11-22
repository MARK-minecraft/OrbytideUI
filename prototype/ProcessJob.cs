using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NativeAssistantPrototype;

/// <summary>
/// Wraps a Windows job object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so the sing-box
/// child process can never outlive this application, even when the app is force-killed
/// or crashes before <see cref="SingBoxManager.Dispose"/> runs.
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    private IntPtr handle;
    private bool disposed;

    public ProcessJob()
    {
        try
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero)
            {
                return;
            }

            var information = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose
                }
            };

            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(information, buffer, false);
                if (!SetInformationJobObject(handle, JobObjectInfoTypeExtendedLimitInformation, buffer, (uint)size))
                {
                    Close();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Creating the sing-box job object failed: {exception.Message}");
            Close();
        }
    }

    public bool IsValid => handle != IntPtr.Zero;

    public void Assign(Process process)
    {
        if (handle == IntPtr.Zero || disposed)
        {
            return;
        }

        try
        {
            if (!AssignProcessToJobObject(handle, process.Handle))
            {
                PrototypeLog.Write($"Assigning sing-box to the job object failed ({Marshal.GetLastWin32Error()}); falling back to explicit kill.");
            }
        }
        catch (Exception exception)
        {
            PrototypeLog.Write($"Assigning sing-box to the job object threw: {exception.Message}");
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Close();
    }

    private void Close()
    {
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            CloseHandle(handle);
        }
        catch
        {
            // ignored
        }

        handle = IntPtr.Zero;
    }

    private const int JobObjectInfoTypeExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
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
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
