using System.Runtime.InteropServices;
using Semaphore.Core.Pty;

namespace Semaphore.Core.Host;

/// <summary>Journal de l'hôte (<c>~/.cache/semaphore/host.log</c>), tronqué quand il dépasse 1 Mo.</summary>
internal sealed class HostLog : IDisposable
{
    private const long MaxBytes = 1_000_000;
    private readonly object _lock = new();
    private readonly FileStream _stream;
    private readonly StreamWriter _writer;

    internal HostLog(string path)
    {
        var mode = File.Exists(path) && new FileInfo(path).Length > MaxBytes ? FileMode.Create : FileMode.Append;
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _stream = new FileStream(path, options);
        _writer = new StreamWriter(_stream) { AutoFlush = true };
    }

    internal TextWriter Writer => _writer;

    /// <summary>Descripteur du fichier (Unix), pour y rediriger les flux standard du processus.</summary>
    internal int Descriptor => (int)_stream.SafeFileHandle.DangerousGetHandle();

    internal void Write(string message)
    {
        lock (_lock)
        {
            try
            {
                _writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // un journal qui ne s'écrit plus ne doit pas arrêter l'hôte
            }
        }
    }

    public void Dispose()
    {
        lock (_lock) _writer.Dispose();
    }
}

/// <summary>
/// Processus de l'hôte de sessions (<c>sem host</c>) : instance unique par utilisateur (verrou sur le fichier pid), détaché du terminal,
/// journal dans <c>host.log</c>, arrêt automatique après inactivité.
/// </summary>
public static class HostDaemon
{
    // Gardée vivante pour toute la durée du processus : une inscription collectée par le GC ne protège plus de rien.
    private static PosixSignalRegistration? HangupRegistration;

    /// <summary>Sert jusqu'à l'arrêt de l'hôte. Code de sortie : 0 (arrêt normal ou hôte déjà actif), 1 (échec de démarrage).</summary>
    public static int Run(HostPaths paths, TimeSpan idleTimeout, string version)
    {
        paths.EnsureDirectories();
        using var log = new HostLog(paths.LogFile);
        Console.SetOut(log.Writer);
        Console.SetError(log.Writer);
        if (!OperatingSystem.IsWindows()) DetachFromTerminal(log);

        FileStream lockFile;
        try
        {
            // Verrou exclusif tenu pendant toute la vie du processus, libéré par le système à sa mort : plus fiable qu'un pid périmé.
            // Le fichier pid, lui, reste lisible par tout le monde.
            lockFile = new FileStream(paths.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            log.Write("Un hôte est déjà actif : ce processus s'arrête.");
            return 0;
        }

        using (lockFile)
        {
            File.WriteAllText(paths.PidFile, Environment.ProcessId.ToString());

            AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Write($"Exception non gérée : {e.ExceptionObject}");
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.Write($"Exception de tâche non observée : {e.Exception}");
                e.SetObserved();
            };

            using var host = new SessionHost(new HostOptions(paths.SocketPath) { IdleTimeout = idleTimeout, Log = log.Write, Version = version });
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => host.Stop());
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
            {
                context.Cancel = true;
                host.Stop();
            });
            try
            {
                host.Start();
            }
            catch (SemException ex)
            {
                log.Write($"Démarrage impossible : {ex.Message}");
                return 1;
            }
            host.Stopped.Wait();
            try
            {
                File.Delete(paths.PidFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // sera réécrit au prochain démarrage
            }
            return 0;
        }
    }

    // Unix : le terminal qui a lancé l'hôte peut se fermer sans l'atteindre (nouvelle session, SIGHUP ignoré, flux standard dans le journal).
    private static void DetachFromTerminal(HostLog log)
    {
        Libc.setsid(); // échoue (sans conséquence) si le lanceur a déjà créé la session
        HangupRegistration = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true);
        try
        {
            using var devNull = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.ReadWrite);
            Libc.dup2((int)devNull.DangerousGetHandle(), 0);
            Libc.dup2(log.Descriptor, 1);
            Libc.dup2(log.Descriptor, 2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write($"Redirection des flux standard impossible : {ex.Message}");
        }
    }
}
