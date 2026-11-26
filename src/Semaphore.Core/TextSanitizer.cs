using System.Text;

namespace Semaphore.Core;

/// <summary>Neutralise les caractères de contrôle (ESC, OSC, C1…) pour l'affichage et pour send-keys.</summary>
public static class TextSanitizer
{
    /// <summary>Remplace chaque caractère de contrôle (retours à la ligne et tabulations inclus) par une espace.</summary>
    public static string StripControl(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (!text.Any(IsControl)) return text;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) sb.Append(IsControl(c) ? ' ' : c);
        return sb.ToString();
    }

    // Contrôles C0/C1 et surcharges bidirectionnelles (qui peuvent maquiller un texte).
    private static bool IsControl(char c) =>
        char.IsControl(c) || c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069';
}
