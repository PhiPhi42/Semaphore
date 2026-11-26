using System.Reflection;
using Semaphore.Core.Host;

namespace Semaphore.Cli.Infrastructure;

/// <summary>Commande qui lance l'hôte de sessions (<c>sem host</c>), avec le chemin complet de l'exécutable courant.</summary>
public static class HostCommandLine
{
    public static IReadOnlyList<string>? Build(HostPaths paths)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return null;

        var command = new List<string> { exe };
        // Lancé via « dotnet sem.dll » : l'exécutable est dotnet, il faut aussi passer l'assembly.
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            && Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            command.Add(dll);
        command.AddRange(["host", "--dir", paths.Root]);
        return command;
    }
}
