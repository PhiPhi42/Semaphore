namespace Semaphore.Core.Sessions;

/// <summary>Liste les agents personnalisés (<c>agents/*.md</c>) disponibles pour <c>claude --agent</c>.</summary>
public static class AgentDefinitions
{
    public static IReadOnlyList<string> List(ClaudePaths paths, string? projectDirectory)
    {
        var dirs = new List<string> { Path.Combine(paths.Home, "agents") };
        if (!string.IsNullOrEmpty(projectDirectory)) dirs.Add(Path.Combine(projectDirectory, ".claude", "agents"));

        return dirs.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.md"))
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList()!;
    }
}
