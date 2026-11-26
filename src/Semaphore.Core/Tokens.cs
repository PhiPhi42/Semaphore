namespace Semaphore.Core;

/// <summary>Compteurs de tokens d'un message (ou d'une agrégation).</summary>
public readonly record struct TokenCounts(long Input, long Output, long CacheRead, long CacheCreation)
{
    public static readonly TokenCounts Zero = default;

    /// <summary>Taille du contexte occupé : entrée + cache lu + cache créé.</summary>
    public long Context => Input + CacheRead + CacheCreation;

    /// <summary>Tokens « frais » consommés (hors relectures de cache) : entrée + sortie + cache créé.</summary>
    public long Fresh => Input + Output + CacheCreation;

    public long All => Input + Output + CacheRead + CacheCreation;

    public bool IsZero => All == 0;

    public static TokenCounts operator +(TokenCounts a, TokenCounts b) =>
        new(a.Input + b.Input, a.Output + b.Output, a.CacheRead + b.CacheRead, a.CacheCreation + b.CacheCreation);
}
