using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Haa.Engine.Maa;

/// <summary>
/// Wraps a Windows Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
/// so child agent processes (and any grandchildren they spawn) are guaranteed to
/// terminate when the job is closed, terminated, or the host process exits abruptly.
/// </summary>
public sealed partial class WindowsJobObject : IDisposable
{
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private nint _handle;
    private bool _disposed;

    public bool IsSupported => OperatingSystem.IsWindows();
    public bool IsCreated => _handle != nint.Zero;

    public WindowsJobObject(string? name = null)
    {
        if (!OperatingSystem.IsWindows())
            return;

        _handle = CreateJobObjectW(nint.Zero, name);
        if (_handle == nint.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW failed.");

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };

        var length = (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        unsafe
        {
            var ok = SetInformationJobObject(
                _handle,
                JobObjectExtendedLimitInformationClass,
                (nint)(&info),
                length);

            if (!ok)
            {
                var err = Marshal.GetLastWin32Error();
                CloseHandle(_handle);
                _handle = nint.Zero;
                throw new Win32Exception(err, "SetInformationJobObject(KILL_ON_JOB_CLOSE) failed.");
            }
        }
    }

    public bool TryAssignProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (_disposed || _handle == nint.Zero || !OperatingSystem.IsWindows())
            return false;

        try
        {
            if (process.HasExited)
                return false;
            return AssignProcessToJobObject(_handle, process.Handle);
        }
        catch
        {
            return false;
        }
    }

    public bool Terminate(uint exitCode = 1)
    {
        if (_disposed || _handle == nint.Zero || !OperatingSystem.IsWindows())
            return false;

        return TerminateJobObject(_handle, exitCode);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var h = Interlocked.Exchange(ref _handle, nint.Zero);
        if (h != nint.Zero && OperatingSystem.IsWindows())
        {
            CloseHandle(h);
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(
        nint hJob,
        int jobObjectInformationClass,
        nint lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint hJob, uint uExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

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
    private struct JobObjectBasicLimitInformation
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
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
