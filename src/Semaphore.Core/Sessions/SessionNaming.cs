namespace Semaphore.Core.Sessions;

/// <summary>Nom tel que Claude Code l'enregistre pour une session (fichier de session ou état du démon).</summary>
/// <param name="SinceMs">Date (epoch ms) à laquelle ce nom a été posé ; 0 si inconnue.</param>
/// <param name="HasFormerNames">La session a déjà eu d'autres noms : le nom actuel résulte d'un renommage explicite.</param>
public sealed record ClaudeName(string? Name, string? Source, long SinceMs, bool HasFormerNames);

/// <param name="FromClaude">Le nom de Claude a remplacé un <c>@sem-name</c> plus ancien (renommage de l'utilisateur).</param>
public sealed record NameDecision(string Name, bool FromClaude);

/// <summary>
/// Choisit le nom affiché d'une session. Claude Code peut ignorer <c>--name</c> et nomme alors la session « Other » : sem
/// mémorise donc le nom voulu dans la fenêtre tmux (<c>@sem-name</c>, daté par <c>@sem-name-since</c>). Un renommage fait ensuite
/// par l'utilisateur dans Claude (<c>/rename</c>) doit l'emporter.
/// </summary>
public static class SessionNaming
{
    public const string DefaultName = "Other";

    public static NameDecision Resolve(string? semName, long? semSinceMs, ClaudeName claude, string fallback)
    {
        var claudeName = string.IsNullOrWhiteSpace(claude.Name) ? null : claude.Name.Trim();
        if (string.IsNullOrWhiteSpace(semName)) return new NameDecision(claudeName ?? fallback, false); // rien à écraser
        if (claudeName is null) return new NameDecision(semName.Trim(), false);

        // Le nom de Claude l'emporte s'il est postérieur à la pose de @sem-name ET s'il résulte d'un choix explicite :
        // pas un nom automatique (« derived », « auto ») ni le « Other » par défaut (sauf si la session a un historique de noms).
        var automatic = IsOneOf(claude.Source, "derived", "auto");
        var isDefault = claudeName.Equals(DefaultName, StringComparison.OrdinalIgnoreCase) && !claude.HasFormerNames;
        var newer = claude.SinceMs > (semSinceMs ?? 0);
        return !automatic && !isDefault && newer
            ? new NameDecision(claudeName, true)
            : new NameDecision(semName.Trim(), false);
    }

    /// <summary>
    /// Entre le fichier de session et l'état du démon (bg), retient la source la plus récente quand les deux noms diffèrent.
    /// </summary>
    public static ClaudeName MostRecent(ClaudeName fromFile, ClaudeName? fromJob, long jobUpdatedMs)
    {
        if (fromJob is null || string.IsNullOrWhiteSpace(fromJob.Name)) return fromFile;
        if (string.IsNullOrWhiteSpace(fromFile.Name)) return fromJob with { SinceMs = jobUpdatedMs };
        if (fromFile.Name.Equals(fromJob.Name, StringComparison.Ordinal)) return fromFile;
        return jobUpdatedMs > fromFile.SinceMs ? fromJob with { SinceMs = jobUpdatedMs, HasFormerNames = fromFile.HasFormerNames } : fromFile;
    }

    private static bool IsOneOf(string? value, params string[] options) =>
        value != null && options.Any(o => o.Equals(value, StringComparison.OrdinalIgnoreCase));
}
