using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Semaphore.Core.Pty;

/// <summary>
/// Pty Unix (macOS, Linux) : <c>posix_openpt</c> pour le maître, puis lancement de l'enfant par <c>posix_spawn</c> avec une
/// nouvelle session ; l'enfant ouvre l'esclave (sans O_NOCTTY) sur ses descripteurs 0, 1 et 2, ce qui en fait son terminal de contrôle.
/// </summary>
internal sealed class UnixPseudoTerminal : IPseudoTerminal
{
    private static readonly object PtsNameLock = new(); // ptsname n'est pas réentrant

    private readonly int _masterFd;
    private readonly HandleStream _stream;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycle = new(); // Resize et Dispose : le descripteur du maître n'est jamais utilisé après sa fermeture
    private int _disposed;

    private UnixPseudoTerminal(int masterFd, int pid)
    {
        _masterFd = masterFd;
        Pid = pid;
        _stream = new HandleStream(new SafeFileHandle(masterFd, ownsHandle: true), canRead: true, canWrite: true);
        var waiter = new Thread(WaitLoop) { IsBackground = true, Name = $"pty-wait-{pid}" };
        waiter.Start();
    }

    public int Pid { get; }
    public Stream Output => _stream;
    public Stream Input => _stream;
    public bool HasExited => _exit.Task.IsCompleted;
    public Task<int> WaitForExitAsync() => _exit.Task;

    internal static UnixPseudoTerminal Start(PtyStartInfo info)
    {
        var env = PtyCommand.EffectiveEnvironment(info);
        var exe = PtyCommand.ResolveExecutable(info.Command[0], env, info.WorkingDirectory);

        // CLOEXEC : le maître d'une session ne doit pas fuir dans les enfants des autres sessions.
        var master = Libc.posix_openpt(Libc.ORdwr | Libc.ONoctty | Libc.OCloexec);
        if (master < 0) throw new IOException($"posix_openpt a échoué (errno {Marshal.GetLastPInvokeError()}).");
        try
        {
            if (Libc.grantpt(master) != 0 || Libc.unlockpt(master) != 0)
                throw new IOException($"grantpt/unlockpt ont échoué (errno {Marshal.GetLastPInvokeError()}).");
            string slave;
            lock (PtsNameLock)
                slave = Marshal.PtrToStringUTF8(Libc.ptsname(master)) ?? throw new IOException("ptsname a échoué.");

            // Taille initiale posée par l'esclave (macOS refuse TIOCSWINSZ sur un maître dont l'esclave n'a jamais été ouvert). O_NOCTTY :
            // l'hôte, chef de session sans terminal, ne doit pas adopter ce terminal comme le sien. Fermé dès que l'enfant a le sien.
            var held = Libc.open(slave, Libc.ORdwr | Libc.ONoctty | Libc.OCloexec);
            if (held < 0) throw new IOException($"Ouverture de l'esclave du pty impossible (errno {Marshal.GetLastPInvokeError()}).");
            int pid;
            try
            {
                Libc.SetWindowSize(held, info.Cols, info.Rows);

                // Ouvert sans O_NOCTTY par le leader de la nouvelle session : l'esclave devient son terminal de contrôle.
                var actions = new[]
                {
                    SpawnAction.Open(0, slave, Libc.ORdwr),
                    SpawnAction.Dup(0, 1),
                    SpawnAction.Dup(0, 2)
                };
                // macOS : ouvrir l'esclave ne suffit pas à en faire le terminal de contrôle (constaté : ni sleep, ni zsh, ni dotnet ne l'obtiennent,
                // alors que /bin/sh l'acquiert lui-même au démarrage). Sans terminal de contrôle, l'enfant ne reçoit pas SIGWINCH.
                // Un « exec » par /bin/sh garde le même pid et conserve le terminal de contrôle (propriété de la session).
                pid = OperatingSystem.IsMacOS()
                    ? UnixSpawn.Spawn("/bin/sh", ["sh", "-c", "exec \"$@\"", "sh", exe, .. info.Command.Skip(1)], env, info.WorkingDirectory, actions)
                    : UnixSpawn.Spawn(exe, info.Command, env, info.WorkingDirectory, actions);
            }
            finally
            {
                Libc.close(held);
            }
            return new UnixPseudoTerminal(master, pid);
        }
        catch
        {
            Libc.close(master);
            throw;
        }
    }

    public void Resize(int cols, int rows)
    {
        lock (_lifecycle)
        {
            if (_disposed != 0) throw new ObjectDisposedException(nameof(UnixPseudoTerminal));
            Libc.SetWindowSize(_masterFd, Math.Clamp(cols, 1, 1000), Math.Clamp(rows, 1, 1000));
        }
    }

    public void Kill()
    {
        if (HasExited) return;
        // Le groupe d'abord (l'enfant est chef de session et de groupe), puis le processus seul si le groupe a disparu.
        if (Libc.kill(-Pid, Libc.Sighup) != 0) Libc.kill(Pid, Libc.Sighup);
        _ = Task.Run(async () =>
        {
            if (await Task.WhenAny(_exit.Task, Task.Delay(1500)) == _exit.Task) return;
            if (Libc.kill(-Pid, Libc.Sigkill) != 0) Libc.kill(Pid, Libc.Sigkill);
        });
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed != 0) return;
            _disposed = 1;
        }
        Kill();
        _stream.Dispose(); // la poignée n'est libérée qu'après la lecture en cours (et plus aucun Resize n'est accepté)
    }

    private void WaitLoop()
    {
        int status;
        int result;
        do
        {
            result = Libc.waitpid(Pid, out status, 0);
        } while (result < 0 && Marshal.GetLastPInvokeError() == 4); // EINTR

        if (result < 0) _exit.TrySetResult(-1);
        else if ((status & 0x7f) == 0) _exit.TrySetResult((status >> 8) & 0xff); // sortie normale
        else _exit.TrySetResult(128 + (status & 0x7f)); // tué par un signal
    }
}
