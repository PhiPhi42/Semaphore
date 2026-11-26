namespace Semaphore.Core.Sessions;

/// <summary>Désignation d'une session : id court, préfixe de sessionId, nom de fenêtre ou partie du nom.</summary>
public static class SessionResolver
{
    public static SessionView Resolve(IReadOnlyList<SessionView> sessions, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new SemException("Indique une session (id, nom de fenêtre ou partie du nom).");
        key = key.Trim();

        // Du plus précis au plus lâche : on s'arrête à la première étape qui trouve des candidats.
        var stages = new Func<SessionView, bool>[]
        {
            s => Eq(s.Id, key) || Eq(s.SessionId, key),
            s => s.SessionId.StartsWith(key, StringComparison.OrdinalIgnoreCase),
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
        throw new SemException($"Aucune session ne correspond à « {key} ». Essaie « sem ls ».");
    }

    private static bool Eq(string? value, string key) => value != null && value.Equals(key, StringComparison.OrdinalIgnoreCase);

    private static bool Has(string? value, string key) => value != null && value.Contains(key, StringComparison.OrdinalIgnoreCase);
}
