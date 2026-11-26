namespace Semaphore.Core.Sessions;

/// <summary>Désignation d'une session : id court, préfixe de sessionId, nom de fenêtre ou partie du nom.</summary>
public static class SessionResolver
{
    /// <summary>Longueur minimale d'un préfixe de sessionId (évite qu'« a » désigne n'importe quelle session).</summary>
    public const int MinPrefixLength = 4;

    public static SessionView Resolve(IReadOnlyList<SessionView> sessions, string key) =>
        TryResolve(sessions, key) ?? throw new SemException($"Aucune session ne correspond à « {key.Trim()} ». Essaie « sem ls ».");

    /// <summary>Renvoie null si aucune session ne correspond ; lève une erreur si la clé est ambiguë.</summary>
    public static SessionView? TryResolve(IReadOnlyList<SessionView> sessions, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new SemException("Indique une session (id, nom de fenêtre ou partie du nom).");
        key = key.Trim();

        // Du plus précis au plus lâche : on s'arrête à la première étape qui trouve des candidats.
        var stages = new Func<SessionView, bool>[]
        {
            s => Eq(s.Id, key) || Eq(s.SessionId, key) || Eq(s.JobId, key),
            s => key.Length >= MinPrefixLength && (s.SessionId.StartsWith(key, StringComparison.OrdinalIgnoreCase)
                                                   || (s.JobId != null && s.JobId.StartsWith(key, StringComparison.OrdinalIgnoreCase))),
            s => Eq(s.WindowName, key) || Eq(s.Name, key) || Eq(s.Project, key),
            s => Has(s.WindowName, key) || Has(s.Name, key) || Has(s.Project, key)
        };

        foreach (var stage in stages)
        {
            var matches = sessions.Where(stage).ToList();
            if (matches.Count == 1) return matches[0];
            if (matches.Count > 1)
                throw new SemException(
                    $"« {key} » est ambigu, candidats : " +
                    string.Join(", ", matches.Select(m => $"{m.Name} ({m.Id})")) + ".");
        }
        return null;
    }

    private static bool Eq(string? value, string key) => value != null && value.Equals(key, StringComparison.OrdinalIgnoreCase);

    private static bool Has(string? value, string key) => value != null && value.Contains(key, StringComparison.OrdinalIgnoreCase);
}
