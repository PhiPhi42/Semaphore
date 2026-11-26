namespace Semaphore.Core;

/// <summary>Technique d'hébergement des sessions Claude.</summary>
public enum BackendKind
{
    Tmux,
    Native
}

/// <summary>D'où vient le choix du backend.</summary>
public enum BackendOrigin
{
    Environment,
    Preference,
    Default
}

public sealed record BackendChoice(BackendKind Kind, BackendOrigin Origin)
{
    public string Name => Kind == BackendKind.Native ? "native" : "tmux";
}

/// <summary>
/// Choix du backend : variable <c>SEM_BACKEND</c> (tmux|native), sinon préférence <c>backend</c> de prefs.json, sinon le défaut de la
/// plateforme (Windows : native, ailleurs : tmux). Une valeur inconnue est ignorée : on passe à la source suivante.
/// </summary>
public static class BackendSelection
{
    public const string EnvironmentVariable = "SEM_BACKEND";

    public static BackendChoice Resolve(string? environmentValue, BackendKind? preference, bool windows)
    {
        if (TryParse(environmentValue, out var fromEnvironment)) return new BackendChoice(fromEnvironment, BackendOrigin.Environment);
        if (preference is { } saved) return new BackendChoice(saved, BackendOrigin.Preference);
        return new BackendChoice(DefaultFor(windows), BackendOrigin.Default);
    }

    public static BackendKind DefaultFor(bool windows) => windows ? BackendKind.Native : BackendKind.Tmux;

    /// <summary>Reconnaît « tmux » et « native » (casse indifférente, « natif » accepté).</summary>
    public static bool TryParse(string? text, out BackendKind kind)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "tmux":
                kind = BackendKind.Tmux;
                return true;
            case "native" or "natif":
                kind = BackendKind.Native;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
