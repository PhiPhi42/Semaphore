using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Semaphore.Core.Pty;

/// <summary>Appels Win32 de ConPTY et de création de processus.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsNative
{
    internal const uint ExtendedStartupInfoPresent = 0x00080000;
    internal const uint CreateUnicodeEnvironment = 0x00000400;
    internal const uint CreateNewProcessGroup = 0x00000200;
    internal const uint CreateSuspended = 0x00000004;
    internal const int StartfUseStdHandles = 0x00000100;
    internal const uint DetachedProcess = 0x00000008;
    internal const uint Infinite = 0xFFFFFFFF;
    internal static readonly IntPtr ProcThreadAttributePseudoConsole = (IntPtr)0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreatePipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, IntPtr attributes, uint size);

    [DllImport("kernel32.dll")]
    internal static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);

    [DllImport("kernel32.dll")]
    internal static extern int ResizePseudoConsole(IntPtr console, Coord size);

    [DllImport("kernel32.dll")]
    internal static extern void ClosePseudoConsole(IntPtr console);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    internal static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string? currentDirectory,
        ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr handle);

    // --- job object : un par session, supprimé avec ses processus (KILL_ON_JOB_CLOSE).
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint ResumeThread(IntPtr thread);

    /// <summary>Crée un job object qui tue tous ses processus à sa fermeture ; <see cref="IntPtr.Zero"/> si Windows le refuse (le job reste un renfort, jamais une condition).</summary>
    internal static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION : 144 octets en 64 bits (112 en 32), LimitFlags au décalage 16 dans les deux cas.
        var size = IntPtr.Size == 8 ? 144 : 112;
        var info = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++) Marshal.WriteByte(info, i, 0);
            Marshal.WriteInt32(info, 16, unchecked((int)JobObjectLimitKillOnJobClose));
            if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, info, (uint)size)) return job;
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
        CloseHandle(job);
        return IntPtr.Zero;
    }

    internal static Coord ToCoord(int cols, int rows) => new() { X = (short)cols, Y = (short)rows };

    /// <summary>
    /// Lance un processus coupé de tout terminal, sans fenêtre (<c>DETACHED_PROCESS</c>, nouveau groupe) : il survit à la console de
    /// l'appelant. Aucune poignée n'est héritée.
    /// </summary>
    internal static int StartDetached(IReadOnlyList<string> command)
    {
        var info = new StartupInfoEx { StartupInfo = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() } }; // pas d'attribut étendu : taille de STARTUPINFO
        var commandLine = new StringBuilder(string.Join(' ', command.Select(WindowsCommandLine.Quote)));
        if (!CreateProcessW(command[0], commandLine, IntPtr.Zero, IntPtr.Zero, false, DetachedProcess | CreateNewProcessGroup | CreateUnicodeEnvironment,
                IntPtr.Zero, null, ref info, out var process))
            throw new IOException($"CreateProcess a échoué (erreur Win32 {Marshal.GetLastPInvokeError()}).");
        CloseHandle(process.Thread);
        CloseHandle(process.Process);
        return process.ProcessId;
    }
}
