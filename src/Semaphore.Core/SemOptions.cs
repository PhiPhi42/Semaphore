namespace Semaphore.Core;

/// <summary>Paramètres de Sémaphore (surchargeables par variables d'environnement).</summary>
public sealed record SemOptions
{
    /// <summary>Session tmux dédiée qui contient une fenêtre par session Claude.</summary>
    public string TmuxSession { get; init; } = "sem";

    /// <summary>Dossier où se résolvent les noms de projet (<c>sem new quorum</c>).</summary>
    public string ProjectsRoot { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects");

    /// <summary>Taille de contexte par défaut (tokens).</summary>
    public long ContextMax { get; init; } = 200_000;

    /// <summary>Taille de contexte des modèles « [1m] » (tokens).</summary>
    public long ExtendedContextMax { get; init; } = 1_000_000;

    /// <summary>Durée de validité du résultat de <c>claude agents --json</c>.</summary>
    public TimeSpan AgentsCacheTtl { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Taille de contexte pour un modèle donné ; bascule sur la grande fenêtre si l'usage observé dépasse la limite.</summary>
    public long ContextMaxFor(string? model, long observedContext)
    {
        var max = model != null && model.Contains("[1m]", StringComparison.OrdinalIgnoreCase) ? ExtendedContextMax : ContextMax;
        return observedContext > max ? Math.Max(ExtendedContextMax, observedContext) : max;
    }

    public static SemOptions FromEnvironment()
    {
        var o = new SemOptions();
        if (Env("SEM_TMUX_SESSION") is { } session) o = o with { TmuxSession = session };
        if (Env("SEM_PROJECTS") is { } projects) o = o with { ProjectsRoot = ExpandHome(projects) };
        if (long.TryParse(Env("SEM_CONTEXT_MAX"), out var max) && max > 0) o = o with { ContextMax = max };
        if (long.TryParse(Env("SEM_CONTEXT_MAX_1M"), out var max1m) && max1m > 0) o = o with { ExtendedContextMax = max1m };
        return o;
    }

    public static string ExpandHome(string path)
    {
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
}
