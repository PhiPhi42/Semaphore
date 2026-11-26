using System.Runtime.InteropServices;

namespace Semaphore.Core.Host;

/// <summary>
/// Vérifications des dossiers et de la socket de l'hôte sous Unix : la socket n'a pas d'autre protection que son dossier, et le client
/// lui confie son environnement (clés d'API comprises). Un dossier à nous, en 0700, qui n'est pas un lien symbolique : sinon on refuse
/// (un autre utilisateur aurait pu le créer d'avance dans /tmp). Sans effet sous Windows (le profil de l'utilisateur est déjà protégé).
/// </summary>
internal static class PrivateDirectory
{
    private const int TypeMask = 0xF000, TypeDirectory = 0x4000, TypeSymlink = 0xA000, TypeSocket = 0xC000;
    private const int PermissionMask = 0x1FF, PrivateMode = 0x1C0; // 0700
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // Appels du runtime .NET (libSystem.Native) : lstat et geteuid sans dépendre de la structure stat de chaque plateforme.
    // FileStatus : { int Flags; int Mode; uint Uid; … } — Mode avec les bits de type (S_IFMT).
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr status);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_GetEUid")]
    private static extern uint GetEUid();

    /// <summary>Crée le dossier en 0700 (le restreint s'il est à nous et que <paramref name="tighten"/> le permet) puis le vérifie.</summary>
    internal static void Ensure(string directory, bool tighten)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(directory);
            return;
        }
        System.IO.Directory.CreateDirectory(directory, Private);
        if (tighten && Stat(directory) is { } status && status.Uid == EffectiveUid && (status.Mode & TypeMask) == TypeDirectory)
        {
            try
            {
                File.SetUnixFileMode(directory, Private);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // la vérification qui suit dira si les droits sont acceptables
            }
        }
        VerifyDirectory(directory);
    }

    /// <exception cref="SemException">Lien symbolique, autre propriétaire ou droits différents de 0700.</exception>
    internal static void VerifyDirectory(string directory)
    {
        if (OperatingSystem.IsWindows() || !System.IO.Directory.Exists(directory)) return; // rien à vérifier : la connexion échouera d'elle-même
        var status = Stat(directory);
        if (status is null)
        {
            // Sans lstat natif : ce que .NET sait dire (lien, droits), sans le propriétaire.
            var info = new DirectoryInfo(directory);
            if (info.LinkTarget is not null) throw Unsafe(directory, "c'est un lien symbolique");
            if (File.GetUnixFileMode(directory) != Private) throw Unsafe(directory, "ses droits ne sont pas 0700");
            return;
        }
        if ((status.Value.Mode & TypeMask) == TypeSymlink) throw Unsafe(directory, "c'est un lien symbolique");
        if ((status.Value.Mode & TypeMask) != TypeDirectory) throw Unsafe(directory, "ce n'est pas un dossier");
        if (status.Value.Uid != EffectiveUid) throw Unsafe(directory, $"il appartient à l'utilisateur {status.Value.Uid}, pas à vous ({EffectiveUid})");
        if ((status.Value.Mode & PermissionMask) != PrivateMode)
            throw Unsafe(directory, $"ses droits sont {Convert.ToString(status.Value.Mode & PermissionMask, 8)} au lieu de 700 (chmod 700)");
    }

    /// <summary>Vérifie la socket elle-même si elle existe : une vraie socket, à nous.</summary>
    internal static void VerifySocket(string path)
    {
        if (OperatingSystem.IsWindows() || Stat(path) is not { } status) return;
        if ((status.Mode & TypeMask) != TypeSocket) throw Unsafe(path, "ce n'est pas une socket");
        if (status.Uid != EffectiveUid) throw Unsafe(path, $"elle appartient à l'utilisateur {status.Uid}, pas à vous ({EffectiveUid})");
    }

    private static SemException Unsafe(string path, string reason) =>
        new($"{path} n'est pas sûr pour l'hôte de sessions ({reason}) : sem refuse de s'y connecter. Supprimez-le ou corrigez-le.");

    internal static uint EffectiveUid
    {
        get
        {
            try
            {
                return GetEUid();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return uint.MaxValue;
            }
        }
    }

    /// <summary>Type/droits et propriétaire sans suivre les liens ; null si le chemin n'existe pas ou si lstat natif est indisponible.</summary>
    private static (int Mode, uint Uid)? Stat(string path)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            return LStat(path, buffer) == 0 ? (Marshal.ReadInt32(buffer, 4), (uint)Marshal.ReadInt32(buffer, 8)) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
