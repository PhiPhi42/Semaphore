using System.Runtime.InteropServices;
using Semaphore.Core.Pty;

namespace Semaphore.Core.Host;

/// <summary>Démarre l'hôte de sessions comme processus détaché du terminal de l'appelant.</summary>
public static class HostLauncher
{
    /// <summary>
    /// Lance <paramref name="command"/> (<c>sem host …</c>, chemin complet de l'exécutable en premier) : Unix, nouvelle session par
    /// <c>posix_spawn</c> et flux standard vers le journal ; Windows, <c>DETACHED_PROCESS</c> (sans console ni fenêtre).
    /// </summary>
    public static void Start(IReadOnlyList<string> command, HostPaths paths)
    {
        if (command.Count == 0) throw new SemException("Commande de l'hôte inconnue.");
        paths.EnsureDirectories();
        if (OperatingSystem.IsWindows())
        {
            WindowsNative.StartDetached(command);
            return;
        }

        var actions = new[]
        {
            SpawnAction.Open(0, "/dev/null", Libc.ORdwr),
            SpawnAction.Open(1, paths.LogFile, Libc.OWronly | Libc.OCreat | Libc.OAppend, 0x180), // 0600
            SpawnAction.Dup(1, 2)
        };
        var env = new Dictionary<string, string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        var pid = UnixSpawn.Spawn(command[0], command, env, paths.Root, actions);
        // Récolte l'hôte s'il s'arrête alors que ce client vit encore (sinon il resterait zombie).
        new Thread(() =>
        {
            int result;
            do
            {
                result = Libc.waitpid(pid, out _, 0);
            } while (result < 0 && Marshal.GetLastPInvokeError() == 4); // EINTR
        }) { IsBackground = true, Name = "sem-host-reap" }.Start();
    }
}
