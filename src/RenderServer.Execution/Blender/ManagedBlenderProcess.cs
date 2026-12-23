using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RenderServer.Execution.Blender;

/// <summary>
/// Manages a child Blender process launched with scrubbed environment, strict Windows Job Object
/// assignment (while suspended when using a restricted token), and optional privilege reduction
/// via CreateRestrictedToken(DISABLE_MAX_PRIVILEGE) or a dedicated Windows execution account.
/// </summary>
public sealed class ManagedBlenderProcess : IDisposable
{
    private readonly WindowsJobObject _jobObject;
    private readonly Process _process;
    private readonly StreamReader _standardOutput;
    private readonly StreamReader _standardError;
    private bool _disposed;

    public StreamReader StandardOutput => _standardOutput;
    public StreamReader StandardError => _standardError;
    public bool UsedRestrictedToken { get; }

    private ManagedBlenderProcess(
        WindowsJobObject jobObject,
        Process process,
        StreamReader standardOutput,
        StreamReader standardError,
        bool usedRestrictedToken)
    {
        _jobObject = jobObject;
        _process = process;
        _standardOutput = standardOutput;
        _standardError = standardError;
        UsedRestrictedToken = usedRestrictedToken;
    }

    public static ManagedBlenderProcess Start(
        ProcessStartInfo psi,
        bool useRestrictedToken,
        bool requireWindowsJobObject,
        string? dedicatedUsername = null,
        string? dedicatedDomain = null,
        string? dedicatedPassword = null)
    {
        var jobObject = new WindowsJobObject();
        if (OperatingSystem.IsWindows() && requireWindowsJobObject && !jobObject.IsInitialized)
        {
            jobObject.Dispose();
            throw new InvalidOperationException("Windows Job Object konnte nicht initialisiert werden.");
        }

        // Dedicated Windows execution account takes priority if configured (fail-closed if password is missing)
        if (OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(dedicatedUsername))
        {
            if (string.IsNullOrEmpty(dedicatedPassword))
            {
                jobObject.Dispose();
                throw new InvalidOperationException(
                    $"Für das konfigurierte Blender-Ausführungskonto '{dedicatedUsername}' wurde kein Passwort im Secret Store hinterlegt (--setup-blender-account-password).");
            }

            psi.UserName = dedicatedUsername;
            if (!string.IsNullOrWhiteSpace(dedicatedDomain))
            {
                psi.Domain = dedicatedDomain;
            }

            psi.PasswordInClearText = dedicatedPassword;
            psi.LoadUserProfile = true;
            return StartViaDotNetProcess(psi, jobObject, requireWindowsJobObject, usedRestrictedToken: false);
        }

        // Default Windows hardening: launch suspended with a privilege-stripped restricted token,
        // attach to Windows Job Object before resuming the first thread.
        if (OperatingSystem.IsWindows() && useRestrictedToken)
        {
            return StartWithRestrictedTokenOnWindows(psi, jobObject, requireWindowsJobObject);
        }

        return StartViaDotNetProcess(psi, jobObject, requireWindowsJobObject, usedRestrictedToken: false);
    }

    public Task WaitForExitAsync(CancellationToken cancellationToken)
        => _process.WaitForExitAsync(cancellationToken);

    public int? TryGetExitCode()
    {
        try
        {
            return _process.HasExited ? _process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    public void KillEntireTree()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Closing the Job Object handle on Dispose also guarantees termination of all descendants.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try { _standardOutput.Dispose(); } catch { }
        try { _standardError.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
        _jobObject.Dispose();
    }

    private static ManagedBlenderProcess StartViaDotNetProcess(
        ProcessStartInfo psi,
        WindowsJobObject jobObject,
        bool requireWindowsJobObject,
        bool usedRestrictedToken)
    {
        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            jobObject.AssignProcessOrThrow(proc, requireWindowsJobObject);
            return new ManagedBlenderProcess(jobObject, proc, proc.StandardOutput, proc.StandardError, usedRestrictedToken);
        }
        catch
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            jobObject.Dispose();
            throw;
        }
    }

    private static ManagedBlenderProcess StartWithRestrictedTokenOnWindows(
        ProcessStartInfo psi,
        WindowsJobObject jobObject,
        bool requireWindowsJobObject)
    {
        nint currentToken = nint.Zero;
        nint restrictedToken = nint.Zero;
        nint stdoutRead = nint.Zero, stdoutWrite = nint.Zero;
        nint stderrRead = nint.Zero, stderrWrite = nint.Zero;
        nint envBlock = nint.Zero;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY, out currentToken))
            {
                throw new InvalidOperationException($"OpenProcessToken fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            if (!CreateRestrictedToken(currentToken, DISABLE_MAX_PRIVILEGE, 0, nint.Zero, 0, nint.Zero, 0, nint.Zero, out restrictedToken))
            {
                throw new InvalidOperationException($"CreateRestrictedToken fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true,
                lpSecurityDescriptor = nint.Zero
            };

            if (!CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0) ||
                !SetHandleInformation(stdoutRead, HANDLE_FLAG_INHERIT, 0))
            {
                throw new InvalidOperationException($"CreatePipe(stdout) fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            if (!CreatePipe(out stderrRead, out stderrWrite, ref sa, 0) ||
                !SetHandleInformation(stderrRead, HANDLE_FLAG_INHERIT, 0))
            {
                throw new InvalidOperationException($"CreatePipe(stderr) fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW,
                wShowWindow = 0, // SW_HIDE
                hStdInput = nint.Zero,
                hStdOutput = stdoutWrite,
                hStdError = stderrWrite
            };

            var commandLine = BuildWindowsCommandLine(psi.FileName, psi.ArgumentList);
            var commandLineBuf = (commandLine + '\0').ToCharArray();
            envBlock = BuildUnicodeEnvironmentBlock(psi.Environment);

            const uint creationFlags = CREATE_SUSPENDED | CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;

            if (!CreateProcessAsUserW(
                restrictedToken,
                psi.FileName,
                commandLineBuf,
                nint.Zero,
                nint.Zero,
                true,
                creationFlags,
                envBlock,
                string.IsNullOrEmpty(psi.WorkingDirectory) ? null : psi.WorkingDirectory,
                ref startupInfo,
                out var procInfo))
            {
                throw new InvalidOperationException(
                    $"CreateProcessAsUserW mit eingeschränktem Token fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            try
            {
                // Assign to Windows Job Object BEFORE resuming the primary thread
                if (!jobObject.AssignProcessHandle(procInfo.hProcess))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (requireWindowsJobObject)
                    {
                        TerminateProcess(procInfo.hProcess, 1);
                        throw new InvalidOperationException(
                            $"Blender-Prozess konnte im angehaltenen Zustand nicht dem Windows Job Object zugeordnet werden (Win32-Fehler {err}).");
                    }
                }

                // Close parent copies of write ends so StreamReader observes EOF when child exits
                CloseHandle(stdoutWrite);
                stdoutWrite = nint.Zero;
                CloseHandle(stderrWrite);
                stderrWrite = nint.Zero;

                var managedProc = Process.GetProcessById((int)procInfo.dwProcessId);

                if (ResumeThread(procInfo.hThread) == unchecked((uint)-1))
                {
                    var err = Marshal.GetLastWin32Error();
                    TerminateProcess(procInfo.hProcess, 1);
                    managedProc.Dispose();
                    throw new InvalidOperationException($"ResumeThread fehlgeschlagen (Win32-Fehler {err}).");
                }

                CloseHandle(procInfo.hThread);
                CloseHandle(procInfo.hProcess);

                var outStream = new FileStream(new SafeFileHandle(stdoutRead, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
                stdoutRead = nint.Zero;
                var errStream = new FileStream(new SafeFileHandle(stderrRead, ownsHandle: true), FileAccess.Read, 4096, isAsync: false);
                stderrRead = nint.Zero;

                return new ManagedBlenderProcess(
                    jobObject,
                    managedProc,
                    new StreamReader(outStream, Encoding.UTF8),
                    new StreamReader(errStream, Encoding.UTF8),
                    usedRestrictedToken: true);
            }
            catch
            {
                if (procInfo.hProcess != nint.Zero)
                {
                    TerminateProcess(procInfo.hProcess, 1);
                    CloseHandle(procInfo.hProcess);
                }

                if (procInfo.hThread != nint.Zero)
                {
                    CloseHandle(procInfo.hThread);
                }

                throw;
            }
        }
        catch
        {
            jobObject.Dispose();
            throw;
        }
        finally
        {
            if (envBlock != nint.Zero) Marshal.FreeHGlobal(envBlock);
            if (stdoutWrite != nint.Zero) CloseHandle(stdoutWrite);
            if (stderrWrite != nint.Zero) CloseHandle(stderrWrite);
            if (stdoutRead != nint.Zero) CloseHandle(stdoutRead);
            if (stderrRead != nint.Zero) CloseHandle(stderrRead);
            if (restrictedToken != nint.Zero) CloseHandle(restrictedToken);
            if (currentToken != nint.Zero) CloseHandle(currentToken);
        }
    }

    private static string BuildWindowsCommandLine(string executablePath, IEnumerable<string> arguments)
    {
        var sb = new StringBuilder();
        AppendQuotedArg(sb, executablePath);
        foreach (var arg in arguments)
        {
            sb.Append(' ');
            AppendQuotedArg(sb, arg);
        }

        return sb.ToString();
    }

    private static void AppendQuotedArg(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
    }

    private static nint BuildUnicodeEnvironmentBlock(IDictionary<string, string?> environment)
    {
        var sb = new StringBuilder();
        foreach (var kv in environment.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (kv.Value is null)
            {
                continue;
            }

            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        }

        sb.Append('\0');
        var bytes = Encoding.Unicode.GetBytes(sb.ToString());
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint DISABLE_MAX_PRIVILEGE = 0x01;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001;
    private const uint STARTF_USESHOWWINDOW = 0x00000001;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(
        nint existingTokenHandle,
        uint flags,
        uint disableSidCount,
        nint sidsToDisable,
        uint deletePrivilegeCount,
        nint privilegesToDelete,
        uint restrictedSidCount,
        nint sidsToRestrict,
        out nint newTokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        nint hToken,
        string? lpApplicationName,
        [In, Out] char[] lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out nint hReadPipe, out nint hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public nint lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }
}
