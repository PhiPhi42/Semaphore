using System.Security.Cryptography;
using System.Text;

namespace Semaphore.Core.Host;

/// <summary>Emplacements de l'hôte de sessions : socket, fichier pid (verrou d'instance unique) et journal.</summary>
public sealed record HostPaths(string Root, string SocketPath, string PidFile, string LogFile)
{
    // Limite de sun_path : 104 (macOS), 108 (Linux, Windows) octets, zéro final compris.
    private const int MaxSocketPathBytes = 100;

    /// <summary>
    /// Emplacements dans <paramref name="directory"/> (par défaut <c>~/.cache/semaphore</c>). Si le chemin de la socket dépasse la
    /// limite des sockets de domaine Unix, elle est placée dans un court dossier du répertoire temporaire, propre à ce dossier.
    /// </summary>
    public static HostPaths For(string? directory = null)
    {
        directory = Path.GetFullPath(directory ?? ClaudePaths.DefaultCacheDir());
        var socket = Path.Combine(directory, "host.sock");
        if (Encoding.UTF8.GetByteCount(socket) > MaxSocketPathBytes)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)))[..10].ToLowerInvariant();
            socket = Path.Combine(Path.GetTempPath(), $"sem-{hash}", "h.sock");
        }
        return new HostPaths(directory, socket, Path.Combine(directory, "host.pid"), Path.Combine(directory, "host.log"));
    }

    /// <summary>Fichier dont le verrou exclusif désigne l'hôte unique.</summary>
    public string LockFile => Path.Combine(Root, "host.lock");

    /// <summary>Crée les dossiers, accessibles à l'utilisateur seul sous Unix (la socket n'a pas d'autre protection).</summary>
    public void EnsureDirectories()
    {
        Private(Root);
        if (Path.GetDirectoryName(SocketPath) is { Length: > 0 } socketDir) Private(socketDir);
    }

    private static void Private(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(directory);
            return;
        }
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        System.IO.Directory.CreateDirectory(directory, mode);
        try
        {
            File.SetUnixFileMode(directory, mode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // dossier d'un autre propriétaire : on ne peut pas le restreindre, la socket garde ses droits 0600
        }
    }
}
