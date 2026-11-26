namespace Semaphore.Core.Pty;

/// <summary>Résolution commune du programme et de l'environnement d'un enfant de pseudo-terminal.</summary>
internal static class PtyCommand
{
    /// <summary>Environnement de l'enfant : celui demandé (ou du processus courant), avec TERM par défaut.</summary>
    internal static Dictionary<string, string> EffectiveEnvironment(PtyStartInfo info)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var env = new Dictionary<string, string>(comparer);
        if (info.Environment is { } given)
        {
            foreach (var (key, value) in given) env[key] = value;
        }
        else
        {
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
                if (entry.Key is string key && entry.Value is string value) env[key] = value;
        }
        if (!env.TryGetValue("TERM", out var term) || term is "" or "dumb") env["TERM"] = "xterm-256color";
        return env;
    }

    /// <summary>Chemin complet de l'exécutable (PATH de l'environnement de l'enfant, pas celui de l'hôte).</summary>
    internal static string ResolveExecutable(string name, IReadOnlyDictionary<string, string> env, string workingDirectory)
    {
        var hasDirectory = name.Contains('/') || (OperatingSystem.IsWindows() && name.Contains('\\'));
        string? found;
        if (hasDirectory || Path.IsPathRooted(name))
        {
            var full = Path.GetFullPath(name, workingDirectory);
            found = File.Exists(full) ? full : null;
            if (found is null && OperatingSystem.IsWindows() && Path.GetExtension(full).Length == 0)
                found = new[] { ".exe", ".cmd", ".bat", ".com" }.Select(e => full + e).FirstOrDefault(File.Exists);
        }
        else
        {
            found = ExecutableLocator.Find(name, env.TryGetValue("PATH", out var path) ? path : null);
        }
        return found ?? throw new SemException($"Commande introuvable : {name}");
    }
}
