namespace Semaphore.Core;

/// <summary>Emplacements des données de Claude Code (injectables pour les tests).</summary>
public sealed record ClaudePaths(string Home)
{
    public string SessionsDir => Path.Combine(Home, "sessions");
    public string ProjectsDir => Path.Combine(Home, "projects");

    /// <summary>Configuration globale (<c>~/.claude.json</c>, ou <c>$CLAUDE_CONFIG_DIR/.claude.json</c>) : dossiers approuvés…</summary>
    public string GlobalConfigFile =>
        Path.GetFileName(Home) == ".claude" && Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is null or ""
            ? Path.Combine(Path.GetDirectoryName(Home)!, ".claude.json")
            : Path.Combine(Home, ".claude.json");

    /// <summary>Dossier de cache de Sémaphore (index d'usage).</summary>
    public static string DefaultCacheDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "semaphore");

    public static ClaudePaths Default()
    {
        var env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var home = !string.IsNullOrWhiteSpace(env)
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return new ClaudePaths(home);
    }
}
