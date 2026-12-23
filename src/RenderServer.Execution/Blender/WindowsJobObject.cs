using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RenderServer.Execution.Blender;

/// <summary>
/// Wraps a Windows Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so child Blender processes
/// are deterministically terminated on cancel, timeout, or host crash.
/// Fails closed on Windows when enforcement is enabled.
/// </summary>
public sealed class WindowsJobObject : IDisposable
{
    private nint _handle;
    private bool _disposed;

    public bool IsInitialized => !OperatingSystem.IsWindows() || _handle != nint.Zero;

    public WindowsJobObject()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _handle = CreateJobObjectW(nint.Zero, null);
        if (_handle == nint.Zero)
        {
            return;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };

        var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, ptr, (uint)length))
            {
                CloseHandle(_handle);
                _handle = nint.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public bool AssignProcessHandle(nint processHandle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        if (_handle == nint.Zero || _disposed || processHandle == nint.Zero)
        {
            return false;
        }

        return AssignProcessToJobObject(_handle, processHandle);
    }

    public bool AssignProcess(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            return AssignProcessHandle(process.Handle);
        }
        catch
        {
            return false;
        }
    }

    public void AssignProcessOrThrow(Process process, bool requireJobObject)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (AssignProcess(process))
        {
            return;
        }

        if (!requireJobObject)
        {
            return;
        }

        var err = Marshal.GetLastWin32Error();
        try { process.Kill(entireProcessTree: true); } catch { }
        throw new InvalidOperationException(
            $"Blender-Prozess konnte nicht dem Windows Job Object zugeordnet werden (Win32-Fehler {err}). Ausführung aus Sicherheitsgründen abgebrochen.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (OperatingSystem.IsWindows() && _handle != nint.Zero)
        {
            CloseHandle(_handle);
            _handle = nint.Zero;
        }
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint hJob, int infoType, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
