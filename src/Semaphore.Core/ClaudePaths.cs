namespace Semaphore.Core;

/// <summary>Emplacements des données de Claude Code (injectables pour les tests).</summary>
public sealed record ClaudePaths(string Home)
{
    public string SessionsDir => Path.Combine(Home, "sessions");
    public string ProjectsDir => Path.Combine(Home, "projects");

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
