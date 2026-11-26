using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Semaphore.Core.Pty;

/// <summary>Action sur les descripteurs de l'enfant, exécutée entre le lancement et l'exec.</summary>
internal readonly record struct SpawnAction
{
    private enum Kind { Open, Dup, Close }

    private readonly Kind _kind;
    private readonly int _fd;
    private readonly int _other;
    private readonly string? _path;
    private readonly int _mode;

    private SpawnAction(Kind kind, int fd, int other, string? path, int mode)
    {
        _kind = kind;
        _fd = fd;
        _other = other;
        _path = path;
        _mode = mode;
    }

    /// <summary>Ouvre <paramref name="path"/> sur le descripteur <paramref name="fd"/> de l'enfant (<paramref name="flags"/> : drapeaux open).</summary>
    internal static SpawnAction Open(int fd, string path, int flags, int mode = 0) => new(Kind.Open, fd, flags, path, mode);

    /// <summary>Duplique le descripteur <paramref name="from"/> de l'enfant sur <paramref name="to"/>.</summary>
    internal static SpawnAction Dup(int from, int to) => new(Kind.Dup, from, to, null, 0);

    internal static SpawnAction Close(int fd) => new(Kind.Close, fd, 0, null, 0);

    internal void Apply(IntPtr actions)
    {
        var rc = _kind switch
        {
            Kind.Open => Libc.posix_spawn_file_actions_addopen(actions, _fd, _path!, _other, _mode),
            Kind.Dup => Libc.posix_spawn_file_actions_adddup2(actions, _fd, _other),
            _ => Libc.posix_spawn_file_actions_addclose(actions, _fd)
        };
        UnixSpawn.Check(rc, "posix_spawn_file_actions");
    }
}

/// <summary>
/// Lancement d'un processus Unix par <c>posix_spawn</c>, jamais <c>fork</c> : le runtime .NET est multithread, un fork y est
/// dangereux. L'enfant reçoit sa propre session (<c>POSIX_SPAWN_SETSID</c>), des signaux par défaut et un masque vide.
/// </summary>
internal static class UnixSpawn
{
    internal static void Check(int errno, string what)
    {
        if (errno != 0) throw new IOException($"{what} : {new Win32Exception(errno).Message} (errno {errno}).");
    }

    /// <summary>Lance <paramref name="exe"/> et renvoie son pid. L'enfant n'est pas attendu : l'appelant s'en charge (<c>waitpid</c>).</summary>
    internal static int Spawn(string exe, IReadOnlyList<string> argv, IReadOnlyDictionary<string, string> env, string workingDirectory,
        IReadOnlyList<SpawnAction> actions)
    {
        var allocated = new List<IntPtr>();
        var attr = Marshal.AllocHGlobal(Libc.OpaqueSize);
        var fileActions = Marshal.AllocHGlobal(Libc.OpaqueSize);
        var sigDefault = Marshal.AllocHGlobal(Libc.OpaqueSize);
        var sigMask = Marshal.AllocHGlobal(Libc.OpaqueSize);
        var attrReady = false;
        var actionsReady = false;
        try
        {
            Check(Libc.posix_spawnattr_init(attr), "posix_spawnattr_init");
            attrReady = true;
            Check(Libc.sigemptyset(sigDefault), "sigemptyset");
            Check(Libc.sigemptyset(sigMask), "sigemptyset");
            foreach (var signal in Libc.ResetSignals) Libc.sigaddset(sigDefault, signal);
            Check(Libc.posix_spawnattr_setsigdefault(attr, sigDefault), "posix_spawnattr_setsigdefault");
            Check(Libc.posix_spawnattr_setsigmask(attr, sigMask), "posix_spawnattr_setsigmask");
            Check(Libc.posix_spawnattr_setflags(attr, (short)(Libc.SpawnSetsid | Libc.SpawnSetsigdef | Libc.SpawnSetsigmask)), "posix_spawnattr_setflags");

            Check(Libc.posix_spawn_file_actions_init(fileActions), "posix_spawn_file_actions_init");
            actionsReady = true;
            foreach (var action in actions) action.Apply(fileActions);

            // Dossier de travail : addchdir_np (glibc 2.29, macOS 10.15, musl récent) ; à défaut, un « cd » par /bin/sh avant l'exec.
            var spawnExe = exe;
            var spawnArgv = argv;
            try
            {
                Check(Libc.posix_spawn_file_actions_addchdir_np(fileActions, workingDirectory), "posix_spawn_file_actions_addchdir_np");
            }
            catch (EntryPointNotFoundException)
            {
                spawnExe = "/bin/sh";
                spawnArgv = ["sh", "-c", "cd \"$0\" && exec \"$@\"", workingDirectory, exe, .. argv.Skip(1)];
            }

            var argvPtr = NativeArray(spawnArgv, allocated);
            var envPtr = NativeArray(env.Select(kv => kv.Key + "=" + kv.Value).ToList(), allocated);
            Check(Libc.posix_spawn(out var pid, spawnExe, fileActions, attr, argvPtr, envPtr), $"posix_spawn({exe})");
            return pid;
        }
        finally
        {
            if (actionsReady) Libc.posix_spawn_file_actions_destroy(fileActions);
            if (attrReady) Libc.posix_spawnattr_destroy(attr);
            foreach (var ptr in allocated) Marshal.FreeCoTaskMem(ptr);
            Marshal.FreeHGlobal(attr);
            Marshal.FreeHGlobal(fileActions);
            Marshal.FreeHGlobal(sigDefault);
            Marshal.FreeHGlobal(sigMask);
        }
    }

    // Tableau de chaînes UTF-8 terminé par NULL (argv, envp) ; les blocs sont libérés par l'appelant via « allocated ».
    private static IntPtr NativeArray(IReadOnlyList<string> items, List<IntPtr> allocated)
    {
        var array = Marshal.AllocCoTaskMem((items.Count + 1) * IntPtr.Size);
        allocated.Add(array);
        for (var i = 0; i < items.Count; i++)
        {
            var text = Marshal.StringToCoTaskMemUTF8(items[i]);
            allocated.Add(text);
            Marshal.WriteIntPtr(array, i * IntPtr.Size, text);
        }
        Marshal.WriteIntPtr(array, items.Count * IntPtr.Size, IntPtr.Zero);
        return array;
    }
}
