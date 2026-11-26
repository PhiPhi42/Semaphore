using System.Runtime.InteropServices;

namespace Semaphore.Core.Pty;

/// <summary>Appels système Unix (macOS, Linux) nécessaires aux pseudo-terminaux : jamais de <c>fork</c> depuis le runtime .NET.</summary>
internal static class Libc
{
    internal const int ORdwr = 2;
    internal const int Sighup = 1;
    internal const int Sigkill = 9;

    static Libc()
    {
        // « libc » seul n'est pas toujours résolu sous Linux (libc.so est un script de l'éditeur de liens, absent des images sans dev).
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Libc).Assembly, (name, _, _) =>
                name == "libc" && OperatingSystem.IsLinux() && NativeLibrary.TryLoad("libc.so.6", out var handle) ? handle : IntPtr.Zero);
        }
        catch (InvalidOperationException)
        {
            // résolveur déjà posé pour cet assembly : on garde le comportement par défaut
        }
    }

    // Constantes dont la valeur diffère entre macOS et Linux.
    internal static int ONoctty => OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
    internal static int OCloexec => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    internal static int OCreat => OperatingSystem.IsMacOS() ? 0x200 : 0x40;
    internal static int OAppend => OperatingSystem.IsMacOS() ? 0x8 : 0x400;
    internal static int OWronly => 1;
    internal static int SpawnSetsid => OperatingSystem.IsMacOS() ? 0x400 : 0x80;
    internal const int SpawnSetsigdef = 0x04;
    internal const int SpawnSetsigmask = 0x08;
    internal static nuint Tiocswinsz => OperatingSystem.IsMacOS() ? 0x80087467u : 0x5414u;

    /// <summary>Signaux remis à leur action par défaut chez l'enfant (le runtime .NET ignore SIGPIPE ; l'hôte ignore SIGHUP).</summary>
    internal static int[] ResetSignals => OperatingSystem.IsMacOS()
        ? [1, 2, 3, 13, 14, 15, 20, 18, 21, 22]
        : [1, 2, 3, 13, 14, 15, 17, 20, 21, 22];

    [DllImport("libc", SetLastError = true)]
    internal static extern int posix_openpt(int flags);

    [DllImport("libc", SetLastError = true)]
    internal static extern int grantpt(int fd);

    [DllImport("libc", SetLastError = true)]
    internal static extern int unlockpt(int fd);

    [DllImport("libc", SetLastError = true)]
    internal static extern IntPtr ptsname(int fd);

    [DllImport("libc", SetLastError = true)]
    internal static extern int close(int fd);

    // open est variadique (mode) ; sans O_CREAT, le mode n'est jamais lu : la déclaration à deux arguments est sûre, même sur Apple Silicon.
    [DllImport("libc", SetLastError = true)]
    internal static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    internal static extern int kill(int pid, int signal);

    [DllImport("libc", SetLastError = true)]
    internal static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc", SetLastError = true)]
    internal static extern int setsid();

    [DllImport("libc", SetLastError = true)]
    internal static extern int dup2(int oldFd, int newFd);

    // ioctl est variadique : sur Apple Silicon, les arguments variadiques passent par la pile, pas par les registres.
    // On remplit donc les registres x2 à x7 avec des arguments factices pour que le pointeur arrive sur la pile.
    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_regs(int fd, nuint request, IntPtr arg);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_stack(int fd, nuint request, IntPtr d2, IntPtr d3, IntPtr d4, IntPtr d5, IntPtr d6, IntPtr d7, IntPtr arg);

    internal static void SetWindowSize(int fd, int cols, int rows)
    {
        var ws = Marshal.AllocHGlobal(8);
        try
        {
            Marshal.WriteInt16(ws, 0, (short)rows);
            Marshal.WriteInt16(ws, 2, (short)cols);
            Marshal.WriteInt16(ws, 4, 0);
            Marshal.WriteInt16(ws, 6, 0);
            var result = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ioctl_stack(fd, Tiocswinsz, 0, 0, 0, 0, 0, 0, ws)
                : ioctl_regs(fd, Tiocswinsz, ws);
            if (result != 0) throw new IOException($"TIOCSWINSZ a échoué (errno {Marshal.GetLastPInvokeError()}).");
        }
        finally
        {
            Marshal.FreeHGlobal(ws);
        }
    }

    internal static nuint Tiocgwinsz => OperatingSystem.IsMacOS() ? 0x40087468u : 0x5413u;

    /// <summary>Taille du terminal ouvert sur <paramref name="fd"/> ; null si ce n'est pas un terminal.</summary>
    internal static (int Cols, int Rows)? GetWindowSize(int fd)
    {
        var ws = Marshal.AllocHGlobal(8);
        try
        {
            var result = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ioctl_stack(fd, Tiocgwinsz, 0, 0, 0, 0, 0, 0, ws)
                : ioctl_regs(fd, Tiocgwinsz, ws);
            if (result != 0) return null;
            int rows = (ushort)Marshal.ReadInt16(ws, 0), cols = (ushort)Marshal.ReadInt16(ws, 2);
            return cols > 0 && rows > 0 ? (cols, rows) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(ws);
        }
    }

    // --- terminal de l'utilisateur (mode brut) : la structure termios diffère entre macOS et Linux, on la traite comme un bloc opaque
    // (assez grand pour les deux) que tcgetattr remplit, cfmakeraw modifie et tcsetattr restitue.
    internal const int TermiosBufferSize = 256;
    internal const int Tcsanow = 0;
    internal const short PollIn = 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)]
    internal static extern int tcgetattr(int fd, IntPtr termios);

    [DllImport("libc", SetLastError = true)]
    internal static extern int tcsetattr(int fd, int action, IntPtr termios);

    [DllImport("libc")]
    internal static extern void cfmakeraw(IntPtr termios);

    [DllImport("libc", SetLastError = true)]
    internal static extern int poll(ref PollFd fds, nuint count, int timeoutMs);

    [DllImport("libc", SetLastError = true)]
    internal static extern nint read(int fd, byte[] buffer, nuint count);

    // --- posix_spawn : les types opaques (attributs, actions sur fichiers) sont alloués avec une marge (glibc : 336 et 80 octets).
    internal const int OpaqueSize = 1024;

    [DllImport("libc")]
    internal static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr fileActions, IntPtr attr, IntPtr argv, IntPtr envp);

    [DllImport("libc")]
    internal static extern int posix_spawnattr_init(IntPtr attr);

    [DllImport("libc")]
    internal static extern int posix_spawnattr_destroy(IntPtr attr);

    [DllImport("libc")]
    internal static extern int posix_spawnattr_setflags(IntPtr attr, short flags);

    [DllImport("libc")]
    internal static extern int posix_spawnattr_setsigdefault(IntPtr attr, IntPtr sigset);

    [DllImport("libc")]
    internal static extern int posix_spawnattr_setsigmask(IntPtr attr, IntPtr sigset);

    [DllImport("libc")]
    internal static extern int posix_spawn_file_actions_init(IntPtr actions);

    [DllImport("libc")]
    internal static extern int posix_spawn_file_actions_destroy(IntPtr actions);

    [DllImport("libc")]
    internal static extern int posix_spawn_file_actions_addopen(IntPtr actions, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport("libc")]
    internal static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int fd, int newFd);

    [DllImport("libc")]
    internal static extern int posix_spawn_file_actions_addclose(IntPtr actions, int fd);

    [DllImport("libc")]
    internal static extern int posix_spawn_file_actions_addchdir_np(IntPtr actions, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc")]
    internal static extern int sigemptyset(IntPtr set);

    [DllImport("libc")]
    internal static extern int sigaddset(IntPtr set, int signal);
}
