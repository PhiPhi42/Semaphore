using System.Diagnostics;
using Semaphore.Core.Host;
using Semaphore.Core.Terminal;

namespace Semaphore.Tests.Host;

/// <summary>Le vrai processus <c>sem host</c> : démarrage à la demande par le client, vie détachée, arrêt sur inactivité.</summary>
public class HostDaemonTests
{
    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public void Sem_host_demarre_a_la_demande_heberge_les_sessions_et_s_arrete_seul()
    {
        var dir = TestChild.NewTempDir();
        var paths = HostPaths.For(dir);
        List<string> hostCommand = [TestChild.Dotnet, Path.Combine(AppContext.BaseDirectory, "sem.dll"), "host", "--dir", dir, "--idle", "3"];
        var backend = NativeSessionBackend.ForUser(hostCommand, paths);
        Assert.False(HostClient.CanConnect(paths.SocketPath));
        Assert.Empty(backend.List()); // lister ne démarre pas l'hôte
        Assert.False(HostClient.CanConnect(paths.SocketPath));

        var target = backend.Create(new HostedSessionSpec("sem", "démon", dir, TestChild.Command())); // démarre l'hôte
        var second = NativeSessionBackend.ForUser(null, paths); // un autre client le retrouve par sa socket
        var session = Assert.Single(second.List());
        var host = new HostClient(paths.SocketPath).Call(new HostRequest { Op = HostOps.Ping });

        Assert.Equal(target, session.Target);
        Assert.NotEqual(Environment.ProcessId, host.HostPid); // un autre processus
        Assert.True(IsAlive(host.HostPid!.Value));
        Assert.True(IsAlive(session.Pid));
        using (var pidFile = new FileStream(paths.PidFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(pidFile))
            Assert.Equal(host.HostPid.ToString(), reader.ReadToEnd().Trim());

        // Un second hôte sur le même dossier laisse la place au premier et se termine aussitôt.
        var rival = Process.Start(new ProcessStartInfo(TestChild.Dotnet) { UseShellExecute = false, ArgumentList = { hostCommand[1], "host", "--dir", dir } })!;
        Assert.True(rival.WaitForExit(TextCollector.DefaultTimeout));
        Assert.Equal(0, rival.ExitCode);
        Assert.Equal(target, Assert.Single(second.List()).Target);

        // Sans session ni client, il s'éteint après le délai (3 s) et retire sa socket.
        second.Close(target);
        // On n'interroge pas la socket pendant l'attente : toute connexion compte comme une activité et repousserait l'arrêt.
        TextCollector.Eventually(() => !IsAlive(host.HostPid.Value), "arrêt de l'hôte", TimeSpan.FromSeconds(60));
        Assert.False(File.Exists(paths.SocketPath));
        Assert.False(HostClient.CanConnect(paths.SocketPath));
        Assert.False(File.Exists(paths.PidFile));
        Assert.Contains("Hôte démarré", File.ReadAllText(paths.LogFile));
    }
}
