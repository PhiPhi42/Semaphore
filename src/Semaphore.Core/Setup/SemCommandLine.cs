using System.Text.RegularExpressions;

namespace Semaphore.Core.Setup;

/// <summary>Lignes de commande de <c>sem</c> écrites dans la configuration de Claude Code, et reconnaissance de nos propres entrées.</summary>
public static class SemCommandLine
{
    // « …/sem hook Notification », « "C:/…/sem.exe" hook PermissionRequest » : le nom de l'exécutable est « sem » (ou sem.exe), précédé d'un séparateur ou d'un guillemet.
    private static readonly Regex HookCommand = new(
        @"(?:^|[\s""'/\\])sem(?:\.exe)?[""']?\s+hook\s+(?<event>[A-Za-z]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private static readonly Regex StatusLineCommand = new(
        @"(?:^|[\s""'/\\])sem(?:\.exe)?[""']?\s+statusline(?:$|[\s""'|;&])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Chemin de <c>sem</c> tel qu'il figure dans une commande. Sous Windows, les « \ » deviennent des « / » (Git Bash mange les antislashs, et
    /// <c>C:/…/sem.exe</c> passe partout) et, sans caractère spécial, le chemin n'est PAS entouré de guillemets : une commande qui commence par une chaîne entre
    /// guillemets n'est pas exécutée par PowerShell (il faudrait « &amp; »), alors qu'un chemin nu marche dans Git Bash comme dans PowerShell. Avec un espace
    /// (nom d'utilisateur), les guillemets restent nécessaires (Git Bash seulement). Ailleurs, toujours entre guillemets.
    /// </summary>
    public static string CommandPath(string semPath, bool windows)
    {
        if (!windows) return $"\"{semPath}\"";
        var path = semPath.Replace('\\', '/');
        return path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or ':' or '+' or '@' or '~') ? path : $"\"{path}\"";
    }

    public static string StatusLine(string semPath, bool windows) => $"{CommandPath(semPath, windows)} statusline";

    public static string Hook(string semPath, bool windows, string eventName) => $"{CommandPath(semPath, windows)} hook {eventName}";

    public static bool IsSemStatusLine(string? command) => Matches(StatusLineCommand, command);

    /// <summary>Commande <c>sem hook &lt;événement&gt;</c> pour cet événement (sans tenir compte de la casse).</summary>
    public static bool IsSemHook(string? command, string eventName)
    {
        if (string.IsNullOrEmpty(command)) return false;
        try
        {
            foreach (Match m in HookCommand.Matches(command))
                if (m.Groups["event"].Value.Equals(eventName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (RegexMatchTimeoutException)
        {
            // commande pathologique : pas la nôtre
        }
        return false;
    }

    private static bool Matches(Regex regex, string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        try
        {
            return regex.IsMatch(command);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
