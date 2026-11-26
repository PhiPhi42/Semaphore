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

    /// <summary>
    /// Modèles qui ont la grande fenêtre (<see cref="ExtendedContextMax"/>) sans suffixe « [1m] » : expression régulière sur
    /// l'identifiant du modèle. Par défaut toute la famille 5 (<c>claude-opus-5-5</c>, <c>claude-haiku-5-5</c>…).
    /// À ajuster ici (ou via SEM_CONTEXT_1M_MODELS) quand la famille suivante sort.
    /// </summary>
    public string ExtendedContextModelPattern { get; init; } = DefaultExtendedContextModelPattern;

    public const string DefaultExtendedContextModelPattern = @"^claude-(opus|sonnet|haiku|fable)-5($|[-\[.@])";

    /// <summary>Durée de validité du résultat de <c>claude agents --json</c>.</summary>
    public TimeSpan AgentsCacheTtl { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Taille de contexte pour un modèle donné ; bascule sur la grande fenêtre si l'usage observé dépasse la limite.</summary>
    public long ContextMaxFor(string? model, long observedContext)
    {
        var max = model != null && HasExtendedWindow(model) ? ExtendedContextMax : ContextMax;
        return observedContext > max ? Math.Max(ExtendedContextMax, observedContext) : max;
    }

    private bool HasExtendedWindow(string model)
    {
        if (model.Contains("[1m]", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return !string.IsNullOrEmpty(ExtendedContextModelPattern)
                   && System.Text.RegularExpressions.Regex.IsMatch(model, ExtendedContextModelPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                       TimeSpan.FromMilliseconds(50));
        }
        catch (ArgumentException) // expression invalide : ignorée
        {
            return false;
        }
    }

    public static SemOptions FromEnvironment()
    {
        var o = new SemOptions();
        if (Env("SEM_TMUX_SESSION") is { } session) o = o with { TmuxSession = session };
        if (Env("SEM_PROJECTS") is { } projects) o = o with { ProjectsRoot = ExpandHome(projects) };
        if (long.TryParse(Env("SEM_CONTEXT_MAX"), out var max) && max > 0) o = o with { ContextMax = max };
        if (long.TryParse(Env("SEM_CONTEXT_MAX_1M"), out var max1m) && max1m > 0) o = o with { ExtendedContextMax = max1m };
        if (Env("SEM_CONTEXT_1M_MODELS") is { } pattern) o = o with { ExtendedContextModelPattern = pattern };
        return o;
    }

    public static string ExpandHome(string path)
    {
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // « ~/ » et « ~\ » (Windows) : « ~\ » n'a aucun autre sens sous Unix.
        return path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
}
