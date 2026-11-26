using System.Globalization;
using System.Text;

namespace Semaphore.Core.Sessions;

public static class Slug
{
    private const int MaxLength = 24;
    private const string WorktreeMarker = "/.claude/worktrees/";

    /// <summary>Slug pour un texte libre : minuscules, sans accents, tirets, sans « . » ni « : » (réservés par tmux).</summary>
    public static string Of(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "session";
        var sb = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxLength) slug = slug[..MaxLength].Trim('-');
        return slug.Length == 0 ? "session" : slug;
    }

    /// <summary>
    /// Slug d'un dossier de travail : nom du dossier ; pour un worktree
    /// (<c>…/projet/.claude/worktrees/nom</c>) : « projet-nom ».
    /// </summary>
    public static string ForDirectory(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return "session";
        // Chemins Windows (C:\Users\x\projet) comme Unix : tout est ramené à « / » avant de chercher le marqueur de worktree.
        var path = cwd.Replace('\\', '/').TrimEnd('/');
        var marker = path.IndexOf(WorktreeMarker, StringComparison.Ordinal);
        if (marker > 0)
        {
            var repo = Path.GetFileName(path[..marker]);
            var worktree = path[(marker + WorktreeMarker.Length)..].Split('/')[0];
            return Of($"{repo}-{worktree}");
        }
        return Of(Path.GetFileName(path));
    }

    private const int WindowNameMaxLength = 40;

    /// <summary>
    /// Nom de fenêtre tmux pour un nom de session : accents conservés, caractères de contrôle retirés, « : » et « . »
    /// (réservés par les cibles tmux) remplacés par « - », espaces simplifiés.
    /// </summary>
    public static string WindowName(string? name)
    {
        var cleaned = TextSanitizer.StripControl(name).Replace(':', '-').Replace('.', '-');
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (cleaned.Length > WindowNameMaxLength) cleaned = cleaned[..WindowNameMaxLength].TrimEnd();
        return cleaned.Length == 0 ? "session" : cleaned;
    }

    /// <summary>Rend le slug unique parmi les noms existants (<c>nom</c>, <c>nom-2</c>, <c>nom-3</c>…).</summary>
    public static string Unique(string slug, IEnumerable<string> existing)
    {
        var taken = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(slug)) return slug;
        for (var i = 2; ; i++)
        {
            var candidate = $"{slug}-{i}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }
}
