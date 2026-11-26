namespace Semaphore.Core;

/// <summary>Résout un exécutable via le PATH, puis des dossiers usuels (Homebrew…).</summary>
public static class ExecutableLocator
{
    private static readonly string[] FallbackDirs = ["/usr/local/bin", "/opt/homebrew/bin", "/usr/bin"];

    public static string? Find(string name, string? pathVariable = null, IEnumerable<string>? fallbackDirs = null, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var dirs = (pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(fallbackDirs ?? FallbackDirs);
        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, name);
            if (exists(candidate)) return candidate;
        }
        return null;
    }
}
