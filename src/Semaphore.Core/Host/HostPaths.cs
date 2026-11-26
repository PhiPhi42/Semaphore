using System.Security.Cryptography;
using System.Text;

namespace Semaphore.Core.Host;

/// <summary>Emplacements de l'hôte de sessions : socket, fichier de verrou (instance unique) et journal.</summary>
public sealed record HostPaths(string Root, string SocketPath, string LogFile)
{
    // Limite de sun_path : 104 (macOS), 108 (Linux, Windows) octets, zéro final compris.
    private const int MaxSocketPathBytes = 100;

    /// <summary>
    /// Emplacements dans <paramref name="directory"/> (par défaut <c>~/.cache/semaphore</c>). Si le chemin de la socket dépasse la limite des
    /// sockets de domaine Unix, elle est placée ailleurs : sous Unix dans <c>$XDG_RUNTIME_DIR</c> s'il existe, sinon dans <c>/tmp/sem-&lt;uid&gt;/</c>
    /// (dossier vérifié : à nous, 0700, pas un lien) ; sous Windows dans le dossier temporaire de l'utilisateur.
    /// </summary>
    public static HostPaths For(string? directory = null)
    {
        directory = Path.GetFullPath(directory ?? ClaudePaths.DefaultCacheDir());
        var socket = Path.Combine(directory, "host.sock");
        if (Encoding.UTF8.GetByteCount(socket) > MaxSocketPathBytes)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)))[..10].ToLowerInvariant();
            socket = OperatingSystem.IsWindows()
                ? Path.Combine(Path.GetTempPath(), $"sem-{hash}", "h.sock")
                : Path.Combine(UnixFallbackDirectory(), $"sem-{hash}.sock");
        }
        return new HostPaths(directory, socket, Path.Combine(directory, "host.log"));
    }

    private static string UnixFallbackDirectory()
    {
        if (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && Path.IsPathRooted(runtime) && Directory.Exists(runtime))
            return runtime;
        return Path.Combine("/tmp", $"sem-{PrivateDirectory.EffectiveUid}");
    }

    /// <summary>Fichier dont le verrou exclusif désigne l'hôte unique.</summary>
    public string LockFile => Path.Combine(Root, "host.lock");

    /// <summary>
    /// Crée les dossiers, accessibles à l'utilisateur seul sous Unix (la socket n'a pas d'autre protection) et vérifiés : un dossier qui n'est pas
    /// à nous, qui est un lien symbolique ou dont les droits ne sont pas 0700 est refusé.
    /// </summary>
    /// <exception cref="SemException">Dossier non sûr.</exception>
    public void EnsureDirectories()
    {
        PrivateDirectory.Ensure(Root, tighten: true); // le nôtre : on le restreint
        if (Path.GetDirectoryName(SocketPath) is { Length: > 0 } socketDir && socketDir != Root)
            PrivateDirectory.Ensure(socketDir, tighten: false); // partagé par construction (/tmp, XDG) : il doit déjà être sûr
    }

    /// <summary>Vérifie le dossier de la socket et la socket (avant chaque connexion d'un client).</summary>
    /// <exception cref="SemException">Dossier ou socket non sûrs.</exception>
    public static void VerifySocket(string socketPath)
    {
        if (Path.GetDirectoryName(socketPath) is { Length: > 0 } directory) PrivateDirectory.VerifyDirectory(directory);
        PrivateDirectory.VerifySocket(socketPath);
    }
}
