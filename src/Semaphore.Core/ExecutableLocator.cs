namespace Semaphore.Core;

/// <summary>
/// Résout un exécutable via le PATH, puis des dossiers usuels (Homebrew…). Sous Windows, essaie chaque extension de PATHEXT
/// (<c>claude</c> → <c>claude.exe</c>, <c>claude.cmd</c>…) ; ailleurs, le nom exact.
/// </summary>
public static class ExecutableLocator
{
    private static readonly string[] UnixFallbackDirs = ["/usr/local/bin", "/opt/homebrew/bin", "/usr/bin"];
    private static readonly string[] DefaultWindowsExtensions = [".COM", ".EXE", ".BAT", ".CMD"];

    public static string? Find(string name, string? pathVariable = null, IEnumerable<string>? fallbackDirs = null, Func<string, bool>? exists = null,
        IReadOnlyList<string>? extensions = null)
    {
        exists ??= File.Exists;
        extensions ??= DefaultExtensions();
        var dirs = (pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(fallbackDirs ?? DefaultFallbackDirs());
        foreach (var dir in dirs)
            foreach (var candidate in Candidates(dir, name, extensions))
                if (exists(candidate)) return candidate;
        return null;
    }

    // Nom tel quel d'abord (déjà suivi de son extension, ou Unix), puis nom + chaque extension.
    private static IEnumerable<string> Candidates(string dir, string name, IReadOnlyList<string> extensions)
    {
        var hasExtension = extensions.Any(e => e.Length > 0 && name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (extensions.Count == 0 || hasExtension) yield return Path.Combine(dir, name);
        if (hasExtension) yield break;
        foreach (var extension in extensions)
            if (extension.Length > 0) yield return Path.Combine(dir, name + extension);
    }

    /// <summary>Extensions exécutables : PATHEXT sous Windows, aucune (nom exact) ailleurs.</summary>
    private static IReadOnlyList<string> DefaultExtensions()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var fromEnv = Environment.GetEnvironmentVariable("PATHEXT")?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(e => e.StartsWith('.'))
            .ToArray();
        return fromEnv is { Length: > 0 } ? fromEnv : DefaultWindowsExtensions;
    }

    // Où l'installeur de Claude Code (~\.local\bin) et npm (%APPDATA%\npm) déposent leurs commandes sous Windows.
    private static IEnumerable<string> DefaultFallbackDirs()
    {
        if (!OperatingSystem.IsWindows()) return UnixFallbackDirs;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return [Path.Combine(home, ".local", "bin"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm")];
    }
}
