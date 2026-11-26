using System.Text;

namespace Semaphore.Core.Pty;

/// <summary>Construction de la ligne de commande Windows (sans appel système : testable partout).</summary>
internal static class WindowsCommandLine
{
    /// <summary>Protège un argument pour <c>CommandLineToArgvW</c> et le runtime C (guillemets doublés, barres inverses avant guillemet).</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
            else sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }

    /// <summary>
    /// Ligne de commande complète. Un script (<c>.cmd</c>, <c>.bat</c>, comme le <c>claude.cmd</c> de npm) passe par l'interpréteur
    /// de commandes ; la ligne extérieure reçoit ses guillemets de <c>/s</c>.
    /// </summary>
    internal static (string Application, string CommandLine) Build(string exe, IReadOnlyList<string> command, string? comSpec)
    {
        var quoted = string.Join(' ', command.Skip(1).Select(Quote).Prepend(Quote(exe)));
        var extension = Path.GetExtension(exe);
        if (!extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            return (exe, string.Join(' ', command.Skip(1).Select(Quote).Prepend(Quote(command[0]))));
        RejectUnsafeForShell(command);
        var shell = string.IsNullOrEmpty(comSpec) ? "cmd.exe" : comSpec;
        return (shell, $"{Quote(shell)} /d /s /c \"{quoted}\"");
    }

    /// <summary>
    /// <c>cmd.exe</c> interprète <c>&amp; | &lt; &gt; ^ ( )</c> hors guillemets, développe <c>%variable%</c> et <c>!variable!</c> même entre guillemets, et ne
    /// connaît pas le guillemet échappé : un argument qui en contient pourrait exécuter autre chose. Plutôt que d'échapper à la
    /// volée (le résultat dépend du script lancé), on refuse ; le <c>claude.exe</c> natif n'a pas cette limite.
    /// </summary>
    private static void RejectUnsafeForShell(IReadOnlyList<string> command)
    {
        foreach (var argument in command.Skip(1))
        {
            var unquoted = Quote(argument) == argument;
            if (argument.IndexOfAny(['%', '!', '"']) >= 0 || (unquoted && argument.IndexOfAny(['&', '|', '<', '>', '^', '(', ')']) >= 0))
                throw new SemException(
                    $"L'argument « {argument} » ne peut pas être transmis à un script .cmd sans risque (caractères & | < > ^ ( ) % ! \" interprétés par cmd.exe). " +
                    "Évitez-les, ou utilisez le claude.exe natif.");
        }
    }

    /// <summary>Bloc d'environnement Unicode (« A=1\0B=2\0\0 »), trié comme l'exige CreateProcess.</summary>
    internal static string EnvironmentBlock(IReadOnlyDictionary<string, string> env)
    {
        var sb = new StringBuilder();
        foreach (var (key, value) in env.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(key).Append('=').Append(value).Append('\0');
        return sb.Append('\0').ToString();
    }
}
