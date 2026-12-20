using System.Runtime.InteropServices;

namespace Mail.App.Background;

/// <summary>
/// Starts the app again as the user when it was launched elevated, for example from an elevated terminal.
/// </summary>
/// <remarks>
/// <para>
/// The Windows App SDK shows no notifications in an elevated process: <c>AppNotificationManager.IsSupported</c> gives
/// false, and Register and Show do nothing, with no error. A mail app needs no admin rights, so an elevated launch
/// starts a new copy with the same command line as a child of the shell (Explorer), which gives it the user's normal
/// token, and exits.
/// </para>
/// <para>
/// This occurs only for an elevated token of a split admin account (<c>TokenElevationTypeFull</c>), and only when the
/// shell runs as the same user with a token that is not elevated. With UAC off, or a shell started elevated, a new copy
/// would be elevated again; with an elevation as another admin account, a new copy would run as another user, with
/// other data and credentials. The app then runs as it is, and the notifier logs that notifications are not supported.
/// </para>
/// <para>
/// Loop guard: the new copy gets <c>LEAF_MAIL_RELAUNCHED=1</c> in its environment, never starts again itself, and
/// clears the variable at once.
/// </para>
/// </remarks>
/// <seealso href="https://learn.microsoft.com/windows/win32/procthread/process-creation-flags"/>
/// <seealso href="https://learn.microsoft.com/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute"/>
internal static unsafe partial class Unelevated
{
    private const int TokenElevationType            = 18;
    private const int TokenElevationTypeFull        = 2;
    private const int TokenUser                     = 1;
    private const uint TOKEN_QUERY                  = 0x0008;
    private const uint PROCESS_CREATE_PROCESS       = 0x0080;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const string RelaunchedVariable         = "LEAF_MAIL_RELAUNCHED";
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const nuint PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;

    /// <summary>
    /// Starts the app again as the user when this process is elevated.
    /// </summary>
    /// <returns>True when the new copy started, so this process must exit. False when it runs as the user already,
    /// or the new copy could not start.</returns>
    public static bool Relaunch()
    {
        // The new copy clears the guard, so the processes it starts later do not inherit it.
        if (Environment.GetEnvironmentVariable(RelaunchedVariable) is not null)
        {
            Environment.SetEnvironmentVariable(RelaunchedVariable, null);
            return false;
        }

        if (!IsElevated(GetCurrentProcess()))
        {
            return false;
        }

        // The shell window belongs to Explorer, which normally runs with the user's normal token.
        _ = GetWindowThreadProcessId(GetShellWindow(), out uint shellId);
        nint shell = shellId == 0 ? 0 : OpenProcess(PROCESS_CREATE_PROCESS | PROCESS_QUERY_LIMITED_INFORMATION, false, shellId);
        if (shell == 0)
        {
            return false;
        }

        if (IsElevated(shell) || !SameUser(shell))
        {
            _ = CloseHandle(shell);
            return false;
        }

        nuint size = 0;
        _ = InitializeProcThreadAttributeList(0, 1, 0, &size);
        nint list = Marshal.AllocHGlobal((nint)size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, &size))
            {
                return false;
            }

            try
            {
                var info = new STARTUPINFOEXW { lpAttributeList = list };
                info.StartupInfo.cb = (uint)sizeof(STARTUPINFOEXW);

                // The same command line, so flags such as --background stay.
                // CreateProcessW can write to the command line, so it gets a copy.
                char[] commandLine = ((Marshal.PtrToStringUni(GetCommandLineW()) ?? "") + "\0").ToCharArray();

                // The new copy takes the environment of this process, so it sees the loop guard.
                Environment.SetEnvironmentVariable(RelaunchedVariable, "1");
                fixed (char* line = commandLine)
                {
                    if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_PARENT_PROCESS, &shell, (nuint)sizeof(nint), 0, 0)
                        || !CreateProcessW(Environment.ProcessPath, line, 0, 0, false, EXTENDED_STARTUPINFO_PRESENT, 0, null, &info, out PROCESS_INFORMATION process))
                    {
                        // The app then runs elevated, and the notifier logs that notifications are not supported.
                        Environment.SetEnvironmentVariable(RelaunchedVariable, null);
                        return false;
                    }

                    // The new copy may bring its window to the front, not behind the terminal.
                    _ = AllowSetForegroundWindow(process.dwProcessId);
                    _ = CloseHandle(process.hThread);
                    _ = CloseHandle(process.hProcess);
                    return true;
                }
            }
            finally
            {
                DeleteProcThreadAttributeList(list);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(list);
            _ = CloseHandle(shell);
        }
    }

    // True for the elevated token of a split admin account. A token that cannot be read gives false.
    private static bool IsElevated(nint process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out nint token))
        {
            return false;
        }

        try
        {
            int type = 0;
            return GetTokenInformation(token, TokenElevationType, &type, sizeof(int), out _) && type == TokenElevationTypeFull;
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    // True when the process runs as the user of this process. A token that cannot be read gives false.
    private static bool SameUser(nint process)
    {
        byte* own   = stackalloc byte[256];
        byte* other = stackalloc byte[256];
        return UserOf(GetCurrentProcess(), own) && UserOf(process, other) && EqualSid(*(nint*)own, *(nint*)other);
    }

    // Writes the TOKEN_USER of a process into a 256-byte buffer. Its first field points to the SID.
    private static bool UserOf(nint process, byte* buffer)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out nint token))
        {
            return false;
        }

        try
        {
            return GetTokenInformation(token, TokenUser, buffer, 256, out _);
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint token, int infoClass, void* info, int length, out int returned);

    [LibraryImport("user32.dll")]
    private static partial nint GetShellWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCommandLineW();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, uint count, uint flags, nuint* size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(string? application, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string? directory, STARTUPINFOEXW* startup,
        out PROCESS_INFORMATION process);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EqualSid(nint sid1, nint sid2);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);
}
