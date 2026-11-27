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
        // Entre guillemets doubles, un shell interprète \ " $ et ` : ils sont protégés (un chemin ordinaire n'en contient pas).
        if (!windows) return "\"" + semPath.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`") + "\"";
        var path = semPath.Replace('\\', '/');
        return path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or ':' or '+' or '@' or '~') ? path : $"\"{path}\"";
    }

    public static string StatusLine(string semPath, bool windows) => $"{CommandPath(semPath, windows)} statusline";

    public static string Hook(string semPath, bool windows, string eventName) => $"{CommandPath(semPath, windows)} hook {eventName}";

    /// <summary>
    /// Premier mot d'une commande (le programme) et le reste : « "/p/sem" hook X » donne (« /p/sem », « hook X »). Les guillemets doubles sont retirés et les
    /// échappements de <see cref="CommandPath"/> annulés.
    /// </summary>
    public static (string Program, string Arguments) Split(string command)
    {
        var text = command.Trim();
        if (text.StartsWith('"'))
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 1; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '\\' or '"' or '$' or '`') sb.Append(text[++i]);
                else if (text[i] == '"') return (sb.ToString(), text[(i + 1)..].Trim());
                else sb.Append(text[i]);
            }
            return (sb.ToString(), "");
        }
        var parts = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? ("", "") : (parts[0], parts.Length > 1 ? parts[1].Trim() : "");
    }

    /// <summary>
    /// Commande nue de sem : « &lt;chemin de sem&gt; &lt;sous-commande&gt; » et rien d'autre (ni tube, ni « ; », ni script autour). Seules ces commandes sont réécrites ou
    /// retirées par <c>sem setup</c> ; une commande composée qui appelle sem n'est jamais touchée.
    /// </summary>
    public static bool IsPlain(string? command, string subcommand)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var (program, rest) = Split(command);
        return System.IO.Path.GetFileNameWithoutExtension(program.Replace('\\', '/')).Equals("sem", StringComparison.OrdinalIgnoreCase)
               && rest.Equals(subcommand, StringComparison.OrdinalIgnoreCase);
    }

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
